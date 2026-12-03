using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace QuickBooksServiceHost
{
    internal static class OpportunityDocumentQuery
    {
        private static readonly Regex Marker = new Regex(@"(?<![A-Za-z0-9])WB-[a-f0-9]{32}(?![A-Za-z0-9])");
        // Desktop Premier copies the estimate number into this editable memo on conversion.
        private static readonly Regex ConversionMemo = new Regex(@"\AEstimate ([0-9]{1,11}|TEST-[A-Z2-7]{6}):\z");

        internal static Dictionary<XElement, string> MemoEstimateIds(IEnumerable<XElement> orders,
            Func<string, string> processRequest)
        {
            var candidates = orders.Where(order => EstimateIds(order).Length == 0)
                .Select(order => new {
                    Order = order,
                    Customer = (string)order.Element("CustomerRef")?.Element("ListID"),
                    Memo = ConversionMemo.Match((string)order.Element("Memo") ?? "")
                }).Where(x => x.Memo.Success && !string.IsNullOrEmpty(x.Customer)).ToArray();
            var result = new Dictionary<XElement, string>();
            if (candidates.Length == 0) return result;

            // A single RefNumber-list query returns warning 500 with partial results if any number is absent.
            // Keep each status independent while using one SDK call per page of orders.
            var references = candidates.Select(x => x.Memo.Groups[1].Value).Distinct().ToArray();
            var queries = references.Select((r, i) => new XElement("EstimateQueryRq", new XAttribute("requestID", i),
                new XElement("RefNumber", r),
                new[] { "TxnID", "RefNumber", "CustomerRef" }.Select(n => new XElement("IncludeRetElement", n))));
            var envelope = new XElement("QBXML", new XElement("QBXMLMsgsRq", new XAttribute("onError", "continueOnError"), queries));
            var response = processRequest("<?xml version=\"1.0\"?><?qbxml version=\"13.0\"?>" + envelope);
            var estimates = new Dictionary<string, XElement>(StringComparer.Ordinal);
            foreach (var reply in XDocument.Parse(response).Descendants("EstimateQueryRs"))
            {
                int i = (int)reply.Attribute("requestID");
                var found = ReadMatches(reply, "Estimate").ToArray();
                if (found.Length == 1 && (string)found[0].Element("RefNumber") == references[i])
                    estimates.Add(references[i], found[0]);
            }
            foreach (var candidate in candidates)
            {
                if (!estimates.TryGetValue(candidate.Memo.Groups[1].Value, out var estimate)
                    || (string)estimate.Element("CustomerRef")?.Element("ListID") != candidate.Customer)
                    continue;
                string txn = (string)estimate.Element("TxnID");
                if (!string.IsNullOrWhiteSpace(txn)) result.Add(candidate.Order, txn);
            }
            return result;
        }

        internal static string[] EstimateIds(XElement order)
        {
            return order.Elements("LinkedTxn").Where(link => (string)link.Element("TxnType") == "Estimate")
                .Select(link => (string)link.Element("TxnID")).Distinct().ToArray();
        }

        internal static IEnumerable<string> ReceiptKeys(XElement order, Func<string, string> key)
        {
            string txn = (string)order.Element("TxnID");
            if (string.IsNullOrEmpty(txn)) yield break;
            yield return key(txn);
            var estimates = EstimateIds(order);
            if (estimates.Length == 1 && !string.IsNullOrEmpty(estimates[0]))
                yield return key(estimates[0]);
        }

        internal static string MatchOrder(XElement order, Func<string, string> key,
            IDictionary<string, string> receipts, Func<string, string> query, string memoEstimateId = null)
        {
            var matches = ReceiptKeys(order, key).Where(receipts.ContainsKey)
                .Select(k => receipts[k]).Distinct().ToArray();
            // A direct send receipt takes precedence over editable memo text.
            if (matches.Length == 0 && memoEstimateId != null && EstimateIds(order).Length == 0
                && receipts.TryGetValue(key(memoEstimateId), out var memoMarker))
                matches = new[] { memoMarker };
            if (matches.Length == 0) return OrderMarker(order, query);
            if (matches.Length != 1 || EstimateIds(order).Length > 1) return null;
            var oldMarkers = DocumentMarkers(order, "SalesOrderLineRet");
            return oldMarkers.All(marker => marker == matches[0]) ? matches[0] : null;
        }

        internal static string OrderMarker(XElement order, Func<string, string> processRequest = null)
        {
            var markers = DocumentMarkers(order, "SalesOrderLineRet");
            if (markers.Length > 0) return markers.Length == 1 ? markers[0] : null;
            if (processRequest == null) return null;

            // A partial conversion can omit the marked estimate line from the sales order.
            var estimates = EstimateIds(order);
            if (estimates.Length != 1 || string.IsNullOrEmpty(estimates[0])) return null;
            var query = new XElement("EstimateQueryRq", new XElement("TxnID", estimates[0]),
                new XElement("IncludeLineItems", "true"));
            var request = new XElement("QBXML", new XElement("QBXMLMsgsRq", new XAttribute("onError", "stopOnError"), query));
            var matches = ReadMatches(processRequest("<?xml version=\"1.0\"?><?qbxml version=\"13.0\"?>" + request), "Estimate").ToArray();
            if (matches.Length != 1 || (string)matches[0].Element("TxnID") != estimates[0]) return null;
            markers = DocumentMarkers(matches[0], "EstimateLineRet");
            return markers.Length == 1 ? markers[0] : null;
        }

        private static string[] DocumentMarkers(XElement document, string lineType)
        {
            var fields = document.Elements("Memo").Concat(document.Descendants(lineType).Elements("Desc"));
            return fields.SelectMany(field => Marker.Matches(field.Value).Cast<Match>())
                .Select(match => match.Value).Distinct().ToArray();
        }

        internal static IEnumerable<XElement> ReadMatches(string xml, string type)
        {
            return ReadMatches(XDocument.Parse(xml).Descendants(type + "QueryRs").Single(), type);
        }

        private static IEnumerable<XElement> ReadMatches(XElement response, string type)
        {
            var matches = response.Elements(type + "Ret").ToArray();
            string status = (string)response.Attribute("statusCode");
            if (status == "0") return matches;
            if (status == "1" || (status == "500" && (string)response.Attribute("statusSeverity") == "Warn" && matches.Length == 0))
                return Enumerable.Empty<XElement>();
            throw new InvalidDataException("QuickBooks rejected the document lookup.");
        }
    }
}
