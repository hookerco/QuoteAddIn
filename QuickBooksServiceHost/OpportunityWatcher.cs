using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Web.Script.Serialization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using QBRequestLibrary;

namespace QuickBooksServiceHost
{
    internal sealed class OpportunityWatcher : IDisposable
    {
        private readonly string company;
        private readonly Uri endpoint;
        private readonly Uri checkEndpoint;
        private readonly DateTime since;
        private readonly HttpClient http;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly Thread thread;
        private readonly ISet<string> freightItems = OpportunityOrderValue.ExcludedItems(
            Environment.GetEnvironmentVariable("QB_OPPORTUNITY_FREIGHT_ITEMS"));
        private string lastStatus;

        public static OpportunityWatcher Start()
        {
            string file = Environment.GetEnvironmentVariable("QB_OPPORTUNITY_COMPANY");
            if (string.IsNullOrWhiteSpace(file)) return null;
            string url = Environment.GetEnvironmentVariable("QB_OPPORTUNITY_WORKBENCH");
            string token = Environment.GetEnvironmentVariable("QUOTE_MODULEV2_QB_CONVERSION_TOKEN");
            string start = Environment.GetEnvironmentVariable("QB_OPPORTUNITY_SINCE");
            Uri uri;
            DateTime date;
            if (!Path.IsPathRooted(file) || !Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                !(uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback)) ||
                !string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrWhiteSpace(token) ||
                !DateTime.TryParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out date) || date.Year < 1900)
            {
                Console.Error.WriteLine("Opportunity sync disabled. Verify the company, Workbench URL, start date and token.");
                return null;
            }
            return new OpportunityWatcher(QuickBooksTransactionKey.CompanyPath(file), uri, token, date);
        }

        private OpportunityWatcher(string file, Uri uri, string token, DateTime date)
        {
            company = file;
            endpoint = new Uri(uri, "/api/opportunities/quickbooks-conversion");
            checkEndpoint = new Uri(uri, "/api/opportunities/quickbooks-check");
            since = date;
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseDefaultCredentials = uri.Scheme == "https" });
            http.Timeout = TimeSpan.FromSeconds(20);
            http.DefaultRequestHeaders.Add("X-Workbench-Conversion-Token", token);
            thread = new Thread(Run) { IsBackground = true, Name = "QuickBooks opportunity sync" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private void Status(string message)
        {
            if (lastStatus == message) return;
            lastStatus = message;
            Console.WriteLine("Opportunity sync: " + message);
        }

        private void Run()
        {
            DateTime cursor = since;
            long lastScannedRequest = -1;
            var elapsed = new Stopwatch();
            var serializer = new JavaScriptSerializer();
            var pollInterval = TimeSpan.FromSeconds(5);
            var retryInterval = TimeSpan.FromSeconds(15);
            TimeSpan delay;
            do
            {
                delay = pollInterval;
                try
                {
                    using (var response = http.GetAsync(checkEndpoint, stop.Token).GetAwaiter().GetResult())
                    {
                        response.EnsureSuccessStatusCode();
                        var state = serializer.Deserialize<Dictionary<string, object>>(
                            response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                        object lookup;
                        if (state.TryGetValue("document_lookup", out lookup) && lookup is Dictionary<string, object>)
                        {
                            CompleteDocumentLookup((Dictionary<string, object>)lookup, serializer);
                        }
                        long requested = Convert.ToInt64(state["requested"]);
                        bool pending = requested > Convert.ToInt64(state["completed"]);
                        // Another seat may have acknowledged this request with an older, marker-only host.
                        if (elapsed.IsRunning && elapsed.Elapsed < TimeSpan.FromMinutes(5) && !pending && requested == lastScannedRequest)
                            continue;
                        bool supportsLinks = state.TryGetValue("supports_send_links", out var supported) && Equals(supported, true);
                        DateTime latest = InCompanySession((rp, ticket) => Scan(rp, ticket, cursor, supportsLinks));
                        using (var content = new StringContent(serializer.Serialize(new { completed = requested }),
                                                               Encoding.UTF8, "application/json"))
                        using (var receipt = http.PostAsync(checkEndpoint, content, stop.Token).GetAwaiter().GetResult())
                            receipt.EnsureSuccessStatusCode();
                        elapsed.Restart();
                        lastScannedRequest = requested;
                        Console.WriteLine("Opportunity sync: completed " + (pending ? "requested" : "scheduled") + " check.");
                        cursor = latest > since ? latest.AddDays(-1) : since;
                    }
                    Status("connected");
                }
                catch (COMException)
                {
                    Status("waiting for QuickBooks");
                    delay = retryInterval;
                }
                catch (Exception) when (!stop.IsCancellationRequested)
                {
                    Status("sync unavailable; retrying");
                    delay = retryInterval;
                }
                catch (Exception) when (stop.IsCancellationRequested) { break; }
            } while (!stop.Token.WaitHandle.WaitOne(delay));
        }

        private T InCompanySession<T>(Func<object, string, T> read)
        {
            using (QuickBooksSessionGate.Enter(stop.Token))
                return ReadCurrentCompany(read);
        }

        private T ReadCurrentCompany<T>(Func<object, string, T> read)
        {
            dynamic rp = Activator.CreateInstance(Type.GetTypeFromProgID("QBXMLRP2.RequestProcessor", true));
            string ticket = null;
            bool opened = false;
            try
            {
                rp.OpenConnection2("", "Quote Workbench Opportunity Sync", 1);
                opened = true;
                ticket = rp.BeginSession("", 2);
                if (!string.Equals(QuickBooksTransactionKey.CompanyPath((string)rp.GetCurrentCompanyFileName(ticket)), company,
                                   StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Configured company is not open.");
                return read((object)rp, ticket);
            }
            finally
            {
                try { if (ticket != null) rp.EndSession(ticket); }
                finally
                {
                    try { if (opened) rp.CloseConnection(); }
                    finally { Marshal.FinalReleaseComObject((object)rp); }
                }
            }
        }

        private void CompleteDocumentLookup(Dictionary<string, object> task, JavaScriptSerializer serializer)
        {
            var result = new Dictionary<string, object> { ["ticket"] = task["ticket"] };
            try
            {
                result["matches"] = InCompanySession((rp, ticket) => FindDocuments(rp, ticket, task));
            }
            catch (Exception) when (!stop.IsCancellationRequested)
            {
                Status("QuickBooks document lookup failed");
                result["matches"] = Array.Empty<object>();
                result["error"] = "quickbooks_lookup_failed";
            }
            using (var content = new StringContent(serializer.Serialize(result), Encoding.UTF8, "application/json"))
            using (var response = http.PostAsync(new Uri(endpoint, "/api/opportunities/document-results"),
                                                 content, stop.Token).GetAwaiter().GetResult())
            {
                if (!response.IsSuccessStatusCode)
                    Status("Workbench rejected the document result (HTTP " + (int)response.StatusCode + ")");
            }
        }

        private object[] FindDocuments(dynamic rp, string ticket, Dictionary<string, object> task)
        {
            bool salesOrder = (string)task["kind"] == "order";
            string type = salesOrder ? "SalesOrder" : "Estimate";
            var query = new XElement(type + "QueryRq", new XElement("RefNumber", (string)task["reference"]),
                salesOrder ? new XElement("IncludeLineItems", "true") : null,
                salesOrder ? null : new[] { "TxnID", "TxnDate", "RefNumber", "CustomerRef" }
                    .Select(n => new XElement("IncludeRetElement", n)));
            string request = "<?xml version=\"1.0\"?><?qbxml version=\"13.0\"?>" +
                new XElement("QBXML", new XElement("QBXMLMsgsRq", new XAttribute("onError", "stopOnError"), query));
            var matches = OpportunityDocumentQuery.ReadMatches((string)rp.ProcessRequest(ticket, request), type);
            var itemKinds = new Dictionary<string, string>();
            return matches.Select(doc =>
            {
                var match = new Dictionary<string, string>
                {
                    ["key"] = TransactionKey(doc.Element("TxnID").Value),
                    ["reference"] = doc.Element("RefNumber").Value,
                    ["date"] = doc.Element("TxnDate").Value,
                    ["customer"] = (string)doc.Element("CustomerRef")?.Element("FullName") ?? ""
                };
                if (salesOrder)
                {
                    match["net_amount"] = OrderNetAmount((object)rp, ticket, doc, itemKinds);
                    string marker = OpportunityDocumentQuery.OrderMarker(doc);
                    if (marker != null) match["marker"] = marker;
                }
                return (object)match;
            }).ToArray();
        }

        private DateTime Scan(dynamic rp, string ticket, DateTime from, bool supportsLinks)
        {
            string iterator = null;
            DateTime latest = from;
            var itemKinds = new Dictionary<string, string>();
            do
            {
                stop.Token.ThrowIfCancellationRequested();
                var query = new XElement("SalesOrderQueryRq",
                    new XAttribute("iterator", iterator == null ? "Start" : "Continue"),
                    iterator == null ? null : new XAttribute("iteratorID", iterator),
                    new XElement("MaxReturned", 100),
                    iterator == null ? new XElement("ModifiedDateRangeFilter",
                        new XElement("FromModifiedDate", from.ToString("yyyy-MM-dd'T'00:00:00", CultureInfo.InvariantCulture))) : null,
                    new XElement("IncludeLineItems", "true"), new XElement("IncludeLinkedTxns", "true"));
                string request = "<?xml version=\"1.0\"?><?qbxml version=\"13.0\"?>" +
                    new XElement("QBXML", new XElement("QBXMLMsgsRq", new XAttribute("onError", "stopOnError"), query));
                var response = XDocument.Parse((string)rp.ProcessRequest(ticket, request))
                    .Descendants("SalesOrderQueryRs").Single();
                string code = (string)response.Attribute("statusCode");
                if (code != "0" && code != "1") throw new InvalidDataException("Order query failed.");
                var orders = response.Elements("SalesOrderRet").ToArray();
                var memoEstimates = supportsLinks
                    ? OpportunityDocumentQuery.MemoEstimateIds(orders, xml => (string)rp.ProcessRequest(ticket, xml))
                    : new Dictionary<XElement, string>();
                var keys = orders.SelectMany(order => OpportunityDocumentQuery.ReceiptKeys(order, TransactionKey))
                    .Concat(memoEstimates.Values.Select(TransactionKey)).Distinct().ToArray();
                var receipts = supportsLinks ? LookupReceipts(keys) : new Dictionary<string, string>();
                foreach (var order in orders)
                {
                    var modified = DateTimeOffset.Parse((string)order.Element("TimeModified"), CultureInfo.InvariantCulture).Date;
                    if (modified > latest) latest = modified;
                    memoEstimates.TryGetValue(order, out var memoEstimateId);
                    Notify((object)rp, ticket, order, itemKinds, receipts, memoEstimateId);
                }
                if (((int?)response.Attribute("iteratorRemainingCount") ?? 0) == 0) break;
                iterator = (string)response.Attribute("iteratorID");
                if (string.IsNullOrWhiteSpace(iterator)) throw new InvalidDataException("Missing iterator.");
            } while (true);
            return latest;
        }

        private string TransactionKey(string txn) => QuickBooksTransactionKey.FromCanonicalPath(company, txn);

        private Dictionary<string, string> LookupReceipts(string[] keys)
        {
            if (keys.Length == 0) return new Dictionary<string, string>();
            var serializer = new JavaScriptSerializer();
            using (var content = new StringContent(serializer.Serialize(new { keys }), Encoding.UTF8, "application/json"))
            using (var response = http.PostAsync(new Uri(endpoint, "/api/opportunities/quickbooks-send-links"),
                content, stop.Token).GetAwaiter().GetResult())
            {
                response.EnsureSuccessStatusCode();
                return serializer.Deserialize<Dictionary<string, string>>(
                    response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            }
        }

        private string OrderNetAmount(dynamic rp, string ticket, XElement order, Dictionary<string, string> kinds)
        {
            return OpportunityOrderValue.NetAmount(order, freightItems, kinds,
                request => (string)rp.ProcessRequest(ticket, request));
        }

        private void Notify(dynamic rp, string ticket, XElement order, Dictionary<string, string> itemKinds,
            IDictionary<string, string> receipts, string memoEstimateId)
        {
            string txn = (string)order.Element("TxnID");
            if (string.IsNullOrEmpty(txn)) return;
            string marker = OpportunityDocumentQuery.MatchOrder(order, TransactionKey, receipts,
                request => (string)rp.ProcessRequest(ticket, request), memoEstimateId);
            if (marker == null) return;
            string key = TransactionKey(txn);
            string json = new JavaScriptSerializer().Serialize(new
            {
                marker,
                order_key = key,
                net_amount = OrderNetAmount((object)rp, ticket, order, itemKinds),
                reference = (string)order.Element("RefNumber"),
                date = (string)order.Element("TxnDate")
            });
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var response = http.PostAsync(endpoint, content, stop.Token).GetAwaiter().GetResult())
                response.EnsureSuccessStatusCode();
        }

        public void Dispose()
        {
            stop.Cancel();
            if (thread.Join(TimeSpan.FromSeconds(3)))
            {
                http.Dispose();
                stop.Dispose();
            }
        }
    }
}
