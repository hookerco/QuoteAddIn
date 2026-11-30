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
                    string name = ((string)item.Element("FullName") ?? "").Trim();
                    string leaf = name.Substring(name.LastIndexOf(':') + 1).Trim();
                    bool freight = freightItems.Contains(name) || freightItems.Contains(leaf);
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
