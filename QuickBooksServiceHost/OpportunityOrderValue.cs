using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace QuickBooksServiceHost
{
    internal static class OpportunityOrderValue
    {
        internal static ISet<string> ExcludedItems(string configuredFreightItems)
        {
            var items = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Freight", "Freight Charges", "Shipping", "Shipping Charges",
                "Shipping and Handling", "Shipping & Handling", "Sales Tax"
            };
            foreach (string item in (configuredFreightItems ?? "").Split(';').Select(name => name.Trim()))
                if (item.Length > 0) items.Add(item);
            return items;
        }

        internal static string NetAmount(XElement order, ISet<string> freightItems, Func<XElement, string> itemKind)
        {
            var amounts = SumLines(order, freightItems, itemKind);
            return amounts?.Sales.ToString("0.00", CultureInfo.InvariantCulture);
        }

        internal static string NetAmount(XElement order, ISet<string> freightItems,
                                         IDictionary<string, string> itemKinds, Func<string, string> processRequest)
        {
            var missingIds = order.Descendants("SalesOrderLineRet").Elements("ItemRef")
                .Where(item => !IsFreight(item, freightItems))
                .Select(item => (string)item.Element("ListID"))
                .Where(id => !string.IsNullOrEmpty(id) && !itemKinds.ContainsKey(id))
                .Distinct().ToArray();
            if (missingIds.Length > 0)
            {
                var queries = missingIds.Select((id, index) => new XElement("ItemQueryRq",
                    new XAttribute("requestID", index), new XElement("ListID", id),
                    new XElement("IncludeRetElement", "ListID")));
                string request = "<?xml version=\"1.0\"?><?qbxml version=\"13.0\"?>" +
                    new XElement("QBXML", new XElement("QBXMLMsgsRq", new XAttribute("onError", "continueOnError"), queries));
                var replies = XDocument.Parse(processRequest(request)).Descendants("ItemQueryRs")
                    .ToLookup(reply => (string)reply.Attribute("requestID"));
                for (int index = 0; index < missingIds.Length; index++)
                {
                    string id = missingIds[index];
                    var reply = replies[index.ToString(CultureInfo.InvariantCulture)].SingleOrDefault();
                    itemKinds[id] = (string)reply?.Attribute("statusCode") == "0"
                        ? reply.Elements().SingleOrDefault(element => (string)element.Element("ListID") == id)?.Name.LocalName
                        : null;
                }
            }

            return NetAmount(order, freightItems, item =>
            {
                string id = (string)item.Element("ListID");
                return id != null && itemKinds.TryGetValue(id, out string kind) ? kind : null;
            });
        }

        private static bool IsFreight(XElement item, ISet<string> freightItems)
        {
            string name = ((string)item.Element("FullName") ?? "").Trim();
            string leaf = name.Substring(name.LastIndexOf(':') + 1).Trim();
            return freightItems.Contains(name) || freightItems.Contains(leaf);
        }

        private static (decimal Gross, decimal Sales)? SumLines(
            XElement container, ISet<string> freightItems, Func<XElement, string> itemKind)
        {
            decimal gross = 0m;
            decimal sales = 0m;
            var section = (Gross: 0m, Sales: 0m);
            var previous = (Gross: 0m, Sales: 0m);
            bool hasItem = false;
            foreach (var line in container.Elements())
            {
                (decimal Gross, decimal Sales) value;
                if (line.Name == "SalesOrderLineGroupRet")
                {
                    var group = SumLines(line, freightItems, itemKind);
                    if (group == null) return null;
                    value = group.Value;
                }
                else if (line.Name == "SalesOrderLineRet")
                {
                    var item = line.Element("ItemRef");
                    var amountElement = line.Element("Amount");
                    if (item == null)
                    {
                        if (amountElement != null) return null;
                        continue;
                    }
                    bool freight = IsFreight(item, freightItems);
                    string kind = freight ? "" : itemKind(item);
                    if (kind == null) return null;
                    if (kind == "ItemSubtotalRet")
                    {
                        previous = section;
                        section = (0m, 0m);
                        continue;
                    }
                    bool tax = kind == "ItemSalesTaxRet" || kind == "ItemSalesTaxGroupRet";
                    if (!decimal.TryParse((string)amountElement, NumberStyles.Number,
                                          CultureInfo.InvariantCulture, out decimal amount) &&
                        !(tax && amountElement == null))
                        return null;
                    if (kind == "ItemDiscountRet")
                    {
                        amount = -Math.Abs(amount);
                        // A native Discount item applies to the preceding line or subtotal.
                        if (amount != 0m && previous.Gross == 0m) return null;
                        decimal share = amount == 0m ? 0m : previous.Sales / previous.Gross;
                        value = (amount, decimal.Round(amount * share, 2, MidpointRounding.AwayFromZero));
                    }
                    else
                        value = (amount, freight || tax ? 0m : amount);
                }
                else continue;

                hasItem = true;
                gross += value.Gross;
                sales += value.Sales;
                section = (section.Gross + value.Gross, section.Sales + value.Sales);
                previous = value;
            }
            return hasItem ? (gross, sales) : ((decimal Gross, decimal Sales)?)null;
        }
    }
}
