using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using QuickBooksIPCContracts;

namespace QuickBooksConnectorCore
{
    /// <summary>
    /// The single submit-quote code path shared by the connector CLI (stdin/stdout) and
    /// the localhost bridge (HTTP). Parses a <c>to_connector_payload()</c> JSON body into a
    /// <see cref="QBQuoteUploadRequest"/>, submits it over the NetNamedPipe, and returns the
    /// bare <c>{StatusCode, StatusMessage, Data}</c> response JSON. Keeping this in one place
    /// is what stops the CLI and bridge from drifting.
    /// </summary>
    public static class SubmitQuoteHandler
    {
        private static readonly JavaScriptSerializer JsonSerializer = new JavaScriptSerializer
        {
            MaxJsonLength = int.MaxValue,
            RecursionLimit = 100
        };

        /// <summary>
        /// Production path: parse the payload, submit it over the live NetNamedPipe service,
        /// and return the serialized bare response.
        /// </summary>
        public static string Handle(string json)
        {
            return Handle(json, SubmitOverPipe);
        }

        /// <summary>
        /// Parse <paramref name="json"/>, hand the request to <paramref name="submit"/>, and
        /// serialize the bare <c>{StatusCode, StatusMessage, Data}</c> response. The
        /// <paramref name="submit"/> seam lets callers (and tests) substitute the transport
        /// without re-implementing the parse/serialize contract.
        /// </summary>
        public static string HandleLinked(string json, Action<string> log = null)
        {
            return Handle(json, request =>
            {
                using (var connection = new QuickBooksServiceConnection())
                    return connection.Client.SubmitLinkedQuote(request);
            }, log, includeTransactionKey: true);
        }

        public static string HandleWithLogging(string json, Action<string> log)
        {
            return Handle(json, SubmitOverPipe, log);
        }

        public static string Handle(string json,
            Func<QBQuoteUploadRequest, QBStatusResponse<QBQuoteUploadResult>> submit,
            Action<string> log = null, bool includeTransactionKey = false)
        {
            if (submit == null) throw new ArgumentNullException(nameof(submit));
            string attempt = Guid.NewGuid().ToString("N");
            var timer = Stopwatch.StartNew();
            string stage = "parse";
            WriteDiagnostic(log, $"QB submit started; diagnostic_id={attempt}.");
            try
            {
                QBQuoteUploadRequest request = ParseQuoteUploadRequest(json);
                stage = "submit";
                QBStatusResponse<QBQuoteUploadResult> response = submit(request);
                stage = "serialize";
                string result = JsonSerializer.Serialize(ToJsonResponse(response, includeTransactionKey));
                string outcome = response == null ? "missing_response"
                    : response.StatusCode == 0 ? "success" : "rejected";
                string code = response == null ? "missing"
                    : response.StatusCode.ToString(CultureInfo.InvariantCulture);
                WriteDiagnostic(log, $"QB submit completed; diagnostic_id={attempt}; outcome={outcome}; status_code={code}; elapsed_ms={timer.ElapsedMilliseconds}.");
                return result;
            }
            catch (Exception ex)
            {
                string outcome = ex is TimeoutException ? "timeout" : "exception";
                WriteDiagnostic(log, $"QB submit completed; diagnostic_id={attempt}; outcome={outcome}; stage={stage}; exception_type={ex.GetType().Name}; hresult=0x{ex.HResult:X8}; elapsed_ms={timer.ElapsedMilliseconds}.");
                throw;
            }
        }

        private static void WriteDiagnostic(Action<string> log, string message)
        {
            // Diagnostics must neither alter a send nor trigger a retry.
            try { log?.Invoke(message); }
            catch { }
        }

        private static QBStatusResponse<QBQuoteUploadResult> SubmitOverPipe(QBQuoteUploadRequest request)
        {
            using (var connection = new QuickBooksServiceConnection())
            {
                return request.DiscountAmount > 0
                    ? connection.Client.SubmitDiscountedQuote(request)
                    : connection.Client.SubmitQuote(request);
            }
        }

        public static QBQuoteUploadRequest ParseQuoteUploadRequest(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new QuoteRequestParseException("A QBQuoteUploadRequest JSON payload is required.");
            }

            object raw;
            try
            {
                raw = JsonSerializer.DeserializeObject(json);
            }
            catch (Exception ex) when (!(ex is QuoteRequestParseException))
            {
                throw new QuoteRequestParseException("Request body is not valid JSON: " + ex.Message);
            }

            var root = AsDictionary(raw, "request");
            var request = new QBQuoteUploadRequest
            {
                DiscountAmount = GetDiscountAmount(root),
                DiscountDescription = GetString(root, "DiscountDescription", "discount_description"),
                QuoteKind = GetString(root, "QuoteKind", "quoteKind", "quote_kind"),
                ApprovedTestCompanyFingerprints = ParseStrings(
                    GetValue(
                        root,
                        "ApprovedTestCompanyFingerprints",
                        "approvedTestCompanyFingerprints",
                        "approved_test_company_fingerprints"),
                    "approved_test_company_fingerprints"),
                ConfirmedTransactionId = GetString(
                    root,
                    "ConfirmedTransactionId",
                    "confirmedTransactionId",
                    "confirmed_transaction_id"),
                TransactionType = ParseTransactionType(GetValue(root, "TransactionType", "transactionType", "transaction_type")),
                QuoteNumber = GetString(root, "QuoteNumber", "quoteNumber", "quote_number"),
                CustomerAccountNumber = GetString(root, "CustomerAccountNumber", "customerAccountNumber", "customer_account_number"),
                CustomerName = GetString(root, "CustomerName", "customerName", "customer_name"),
                CustomerPO = GetString(root, "CustomerPO", "customerPO", "customerPo", "customer_po"),
                DueDate = GetDateTime(root, "DueDate", "dueDate", "due_date"),
                Customer = ParseCustomer(GetValue(root, "Customer", "customer")),
                Lines = ParseLines(GetValue(root, "Lines", "lines"))
            };

            return request;
        }

        private static decimal GetDiscountAmount(Dictionary<string, object> root)
        {
            object value = GetValue(root, "DiscountAmount", "discount_amount");
            if (value == null) return 0m;
            decimal amount;
            if (value is bool || !decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount) ||
                amount < 0 || decimal.Round(amount, 2) != amount)
                throw new QuoteRequestParseException("DiscountAmount must be a nonnegative decimal amount in cents.");
            return amount;
        }

        private static QBCustomer ParseCustomer(object value)
        {
            if (value == null)
            {
                return null;
            }

            var customer = AsDictionary(value, "customer");
            return new QBCustomer
            {
                Name = GetString(customer, "Name", "name"),
                AccountNumber = GetString(customer, "AccountNumber", "accountNumber", "account_number"),
                PO = GetString(customer, "PO", "po")
            };
        }

        private static List<QBQuoteUploadLine> ParseLines(object value)
        {
            if (value == null)
            {
                return null;
            }

            var lines = new List<QBQuoteUploadLine>();
            object[] lineValues = value as object[];
            if (lineValues == null)
            {
                throw new QuoteRequestParseException("Lines must be a JSON array.");
            }

            for (int i = 0; i < lineValues.Length; ++i)
            {
                var line = AsDictionary(lineValues[i], $"lines[{i}]");
                lines.Add(new QBQuoteUploadLine
                {
                    Description = GetString(line, "Description", "description"),
                    Quantity = GetInt(line, "Quantity", "quantity"),
                    Rate = GetDouble(line, "Rate", "rate"),
                    OverrideNumber = GetString(line, "OverrideNumber", "overrideNumber", "override_number")
                });
            }

            return lines;
        }

        private static List<string> ParseStrings(object value, string path)
        {
            if (value == null)
            {
                return null;
            }

            object[] values = value as object[];
            if (values == null)
            {
                throw new QuoteRequestParseException(path + " must be a JSON array.");
            }

            var strings = new List<string>();
            foreach (object item in values)
            {
                strings.Add(item == null ? null : Convert.ToString(item, CultureInfo.InvariantCulture));
            }
            return strings;
        }

        private static QBQuoteTransactionType ParseTransactionType(object value)
        {
            if (value == null)
            {
                return QBQuoteTransactionType.Estimate;
            }

            if (value is int)
            {
                int numeric = (int)value;
                if (numeric == 0)
                {
                    return QBQuoteTransactionType.Estimate;
                }

                if (numeric == 1)
                {
                    return QBQuoteTransactionType.SalesOrder;
                }
            }

            string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            string normalized = NormalizeKey(text);
            if (normalized == "estimate")
            {
                return QBQuoteTransactionType.Estimate;
            }

            if (normalized == "salesorder")
            {
                return QBQuoteTransactionType.SalesOrder;
            }

            throw new QuoteRequestParseException($"Unsupported TransactionType '{text}'. Use Estimate or SalesOrder.");
        }

        private static Dictionary<string, object> AsDictionary(object value, string path)
        {
            var dictionary = value as Dictionary<string, object>;
            if (dictionary == null)
            {
                throw new QuoteRequestParseException($"{path} must be a JSON object.");
            }

            return dictionary;
        }

        private static object GetValue(Dictionary<string, object> dictionary, params string[] names)
        {
            foreach (string name in names)
            {
                string normalizedName = NormalizeKey(name);
                foreach (KeyValuePair<string, object> pair in dictionary)
                {
                    if (NormalizeKey(pair.Key) == normalizedName)
                    {
                        return pair.Value;
                    }
                }
            }

            return null;
        }

        private static string GetString(Dictionary<string, object> dictionary, params string[] names)
        {
            object value = GetValue(dictionary, names);
            return value == null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static int GetInt(Dictionary<string, object> dictionary, params string[] names)
        {
            object value = GetValue(dictionary, names);
            return value == null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        private static double GetDouble(Dictionary<string, object> dictionary, params string[] names)
        {
            object value = GetValue(dictionary, names);
            return value == null ? 0 : Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }

        private static DateTime GetDateTime(Dictionary<string, object> dictionary, params string[] names)
        {
            object value = GetValue(dictionary, names);
            if (value == null)
            {
                return default(DateTime);
            }

            if (value is DateTime)
            {
                return (DateTime)value;
            }

            string text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(text))
            {
                return default(DateTime);
            }

            Match legacyMatch = Regex.Match(text, @"^/Date\((?<milliseconds>-?\d+)");
            if (legacyMatch.Success)
            {
                long milliseconds = long.Parse(legacyMatch.Groups["milliseconds"].Value, CultureInfo.InvariantCulture);
                return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    .AddMilliseconds(milliseconds)
                    .ToLocalTime();
            }

            return DateTime.Parse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal);
        }

        private static object ToJsonResponse(QBStatusResponse<QBQuoteUploadResult> response, bool includeTransactionKey)
        {
            if (response == null)
            {
                return new Dictionary<string, object>
                {
                    { "StatusCode", 1 },
                    { "StatusMessage", "No response returned from QuickBooks service" },
                    { "Data", null }
                };
            }

            return new Dictionary<string, object>
            {
                { "StatusCode", response.StatusCode },
                { "StatusMessage", response.StatusMessage },
                { "Data", ToJsonResult(response.Data, includeTransactionKey) }
            };
        }

        private static object ToJsonResult(QBQuoteUploadResult result, bool includeTransactionKey)
        {
            if (result == null)
            {
                return null;
            }

            var lines = new List<Dictionary<string, object>>();
            foreach (QBQuoteUploadResolvedLine line in result.Lines ?? new List<QBQuoteUploadResolvedLine>())
            {
                lines.Add(new Dictionary<string, object>
                {
                    { "Number", line.Number },
                    { "Description", line.Description },
                    { "Quantity", line.Quantity },
                    { "Rate", line.Rate },
                    { "CreatedItem", line.CreatedItem }
                });
            }

            var data = new Dictionary<string, object>
            {
                { "TransactionType", result.TransactionType.ToString() },
                { "CustomerName", result.CustomerName },
                { "QuoteNumber", result.QuoteNumber },
                { "TransactionId", result.TransactionId },
                { "AssignedReference", result.AssignedReference },
                { "Lines", lines }
            };
            if (includeTransactionKey) data["TransactionKey"] = result.TransactionKey;
            return data;
        }

        private static string NormalizeKey(string value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            return Regex.Replace(value, @"[\s_\-]", string.Empty).ToLowerInvariant();
        }
    }

    /// <summary>
    /// Produces the schema-validated browser catalog. Its inputs are already limited to
    /// QuickBooks list names, so customer, company-file, transaction, and ListID data cannot
    /// cross the localhost bridge.
    /// </summary>
    public static class CommercialTermsHandler
    {
        private static readonly JavaScriptSerializer JsonSerializer = new JavaScriptSerializer();

        public static string Handle()
        {
            try
            {
                using (var connection = new QuickBooksServiceConnection())
                {
                    return Handle(() => connection.Client.GetCommercialTerms());
                }
            }
            catch
            {
                throw Unavailable();
            }
        }

        public static string Handle(
            Func<QBStatusResponse<QBCommercialTermsCatalog>> fetch)
        {
            try
            {
                QBStatusResponse<QBCommercialTermsCatalog> response = fetch?.Invoke();
                if (response == null || response.StatusCode != 0 || response.Data == null)
                {
                    throw Unavailable();
                }
                return SerializeCatalog(
                    response.Data.CreditTerms,
                    response.Data.ShippingMethods,
                    response.Data.RefreshedAtUtc);
            }
            catch
            {
                throw Unavailable();
            }
        }

        public static string SerializeCatalog(
            IEnumerable<string> creditTerms,
            IEnumerable<string> shippingMethods,
            DateTime refreshedAtUtc)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object>
            {
                { "schema_version", 1 },
                { "credit_terms", SanitizeNames(creditTerms) },
                { "shipping_methods", SanitizeNames(shippingMethods) },
                { "refreshed_at", refreshedAtUtc.ToUniversalTime().ToString("o") }
            });
        }

        private static List<string> SanitizeNames(IEnumerable<string> values)
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string value in values ?? new string[0])
            {
                string name = (value ?? string.Empty).Trim();
                if (name.Length > 0 && seen.Add(name))
                {
                    names.Add(name);
                }
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        private static InvalidOperationException Unavailable()
        {
            return new InvalidOperationException(
                "QuickBooks commercial terms are unavailable.");
        }
    }

    public static class CustomerCommercialTermsHandler
    {
        private static readonly JavaScriptSerializer JsonSerializer = new JavaScriptSerializer();

        public static string Handle(string json)
        {
            CustomerCommercialTermsRequest request = Parse(json);
            try
            {
                using (var connection = new QuickBooksServiceConnection())
                {
                    return Handle(
                        request.AccountNumber,
                        request.Refresh,
                        connection.Client.GetCustomerCommercialTerms);
                }
            }
            catch (QuoteRequestParseException)
            {
                throw;
            }
            catch
            {
                throw Unavailable();
            }
        }

        public static string Handle(
            string accountNumber,
            bool refresh,
            Func<string, bool, QBStatusResponse<QBCustomerCommercialTerms>> fetch)
        {
            try
            {
                QBStatusResponse<QBCustomerCommercialTerms> response =
                    fetch?.Invoke(accountNumber, refresh);
                if (response == null || response.StatusCode != 0 || response.Data == null)
                {
                    throw Unavailable();
                }

                return JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    { "schema_version", 1 },
                    { "credit_terms", Clean(response.Data.CreditTerms) },
                    { "shipping_terms", Clean(response.Data.ShippingTerms) }
                });
            }
            catch
            {
                throw Unavailable();
            }
        }

        private static CustomerCommercialTermsRequest Parse(string json)
        {
            Dictionary<string, object> body;
            try
            {
                body = JsonSerializer.DeserializeObject(json) as Dictionary<string, object>;
            }
            catch
            {
                throw new QuoteRequestParseException("Request body is not valid JSON.");
            }

            object accountValue;
            string accountNumber = body != null && body.TryGetValue("account_number", out accountValue)
                ? Convert.ToString(accountValue)
                : null;
            if (string.IsNullOrWhiteSpace(accountNumber))
            {
                throw new QuoteRequestParseException("account_number is required.");
            }

            object refreshValue;
            bool refresh = body.TryGetValue("refresh", out refreshValue) &&
                Convert.ToBoolean(refreshValue);
            return new CustomerCommercialTermsRequest
            {
                AccountNumber = accountNumber.Trim(),
                Refresh = refresh
            };
        }

        private static string Clean(string value)
        {
            return (value ?? string.Empty).Trim();
        }

        private static InvalidOperationException Unavailable()
        {
            return new InvalidOperationException(
                "QuickBooks customer commercial terms are unavailable.");
        }

        private sealed class CustomerCommercialTermsRequest
        {
            public string AccountNumber { get; set; }
            public bool Refresh { get; set; }
        }
    }
}
