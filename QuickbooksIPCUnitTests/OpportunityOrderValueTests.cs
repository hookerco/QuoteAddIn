using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NUnit.Framework;
using QuickBooksServiceHost;

namespace QuickBooksIPCUnitTests
{
    [TestFixture]
    public class OpportunityOrderValueTests
    {
        [TestCase("1", "Info")]
        [TestCase("500", "Warn")]
        public void ExactOrderLookupReturnsAnEmptyListForNotFound(string status, string severity)
        {
            string response = $"<QBXML><SalesOrderQueryRs statusCode=\"{status}\" statusSeverity=\"{severity}\"/></QBXML>";
            Assert.That(OpportunityDocumentQuery.ReadMatches(response, "SalesOrder"), Is.Empty);
        }

        [Test]
        public void LookupDistinguishesReturnedOrdersFromARejectedRequest()
        {
            const string success = "<QBXML><SalesOrderQueryRs statusCode=\"0\"><SalesOrderRet><RefNumber>SO-SAMPLE</RefNumber>" +
                "</SalesOrderRet></SalesOrderQueryRs></QBXML>";
            const string rejected = "<QBXML><SalesOrderQueryRs statusCode=\"500\" statusSeverity=\"Error\"/></QBXML>";
            Assert.That((string)OpportunityDocumentQuery.ReadMatches(success, "SalesOrder").Single().Element("RefNumber"),
                Is.EqualTo("SO-SAMPLE"));
            Assert.Throws<InvalidDataException>(() => OpportunityDocumentQuery.ReadMatches(rejected, "SalesOrder"));
        }

        [Test]
        public void UsesSignedLineAmountsAndExcludesFreightTaxAndSubtotals()
        {
            var order = XElement.Parse(@"
                <SalesOrderRet>
                  <Subtotal>7150.00</Subtotal><SalesTaxTotal>500.00</SalesTaxTotal><TotalAmount>7650.00</TotalAmount>
                  <SalesOrderLineGroupRet>
                    <TotalAmount>7000.00</TotalAmount>
                    <SalesOrderLineRet><ItemRef><ListID>A</ListID><FullName>Tool</FullName></ItemRef><Amount>7000.00</Amount></SalesOrderLineRet>
                  </SalesOrderLineGroupRet>
                  <SalesOrderLineRet><ItemRef><ListID>B</ListID><FullName>Discount</FullName></ItemRef><Amount>-100.00</Amount></SalesOrderLineRet>
                  <SalesOrderLineRet><ItemRef><ListID>C</ListID><FullName>Fees:Custom freight</FullName></ItemRef><Amount>150.00</Amount></SalesOrderLineRet>
                  <SalesOrderLineRet><ItemRef><ListID>D</ListID><FullName>Regional tax</FullName></ItemRef><Amount>500.00</Amount></SalesOrderLineRet>
                  <SalesOrderLineRet><ItemRef><ListID>E</ListID><FullName>Subtotal</FullName></ItemRef><Amount>7000.00</Amount></SalesOrderLineRet>
                </SalesOrderRet>");
            var freight = OpportunityOrderValue.ExcludedItems("Fees:Custom freight");
            Assert.That(OpportunityOrderValue.NetAmount(order, freight, item =>
            {
                switch ((string)item.Element("ListID"))
                {
                    case "B": return "ItemDiscountRet";
                    case "D": return "ItemSalesTaxRet";
                    case "E": return "ItemSubtotalRet";
                    default: return "ItemServiceRet";
                }
            }), Is.EqualTo("6900.00"));
        }

        [Test]
        public void DistinguishesAConfirmedZeroFromMissingOrderLines()
        {
            var order = XElement.Parse("<SalesOrderRet><SalesOrderLineRet><ItemRef><FullName>Tool</FullName></ItemRef>" +
                "<Amount>0.00</Amount></SalesOrderLineRet></SalesOrderRet>");
            var freight = OpportunityOrderValue.ExcludedItems(null);
            Assert.That(OpportunityOrderValue.NetAmount(order, freight, item => "ItemServiceRet"), Is.EqualTo("0.00"));
            Assert.That(OpportunityOrderValue.NetAmount(order, freight, item => null), Is.Null);
            Assert.That(OpportunityOrderValue.NetAmount(new XElement("SalesOrderRet"), freight,
                item => throw new InvalidOperationException()), Is.Null);
        }

        [TestCase("0", "140.00")]
        [TestCase("500", null)]
        public void BatchesUncachedItemKindsAndPreservesNetAmountRules(string discountStatus, string expected)
        {
            var order = XElement.Parse(@"
                <SalesOrderRet>
                  <SalesOrderLineGroupRet>
                    <SalesOrderLineRet><ItemRef><ListID>A</ListID><FullName>Tool</FullName></ItemRef><Amount>100.00</Amount></SalesOrderLineRet>
                  </SalesOrderLineGroupRet>
                  <SalesOrderLineRet><ItemRef><ListID>A</ListID><FullName>Tool</FullName></ItemRef><Amount>25.00</Amount></SalesOrderLineRet>
                  <SalesOrderLineRet><ItemRef><ListID>B</ListID><FullName>Discount</FullName></ItemRef><Amount>-10.00</Amount></SalesOrderLineRet>
                  <SalesOrderLineRet><ItemRef><ListID>C</ListID><FullName>Labor</FullName></ItemRef><Amount>25.00</Amount></SalesOrderLineRet>
                  <SalesOrderLineRet><ItemRef><ListID>D</ListID><FullName>Freight</FullName></ItemRef><Amount>50.00</Amount></SalesOrderLineRet>
                </SalesOrderRet>");
            var freight = OpportunityOrderValue.ExcludedItems(null);
            var kinds = new Dictionary<string, string> { ["C"] = "ItemServiceRet" };
            int calls = 0;
            string amount = OpportunityOrderValue.NetAmount(order, freight, kinds, xml =>
            {
                calls++;
                var batch = XDocument.Parse(xml).Descendants("QBXMLMsgsRq").Single();
                Assert.That((string)batch.Attribute("onError"), Is.EqualTo("continueOnError"));
                var queries = batch.Elements("ItemQueryRq").ToArray();
                Assert.That(queries.Select(query => (string)query.Element("ListID")), Is.EqualTo(new[] { "A", "B" }));
                Assert.That(queries.Select(query => (string)query.Attribute("requestID")), Is.EqualTo(new[] { "0", "1" }));
                return $@"<QBXML><QBXMLMsgsRs>
                    <ItemQueryRs requestID=""1"" statusCode=""{discountStatus}""><ItemDiscountRet><ListID>B</ListID></ItemDiscountRet></ItemQueryRs>
                    <ItemQueryRs requestID=""0"" statusCode=""0""><ItemNonInventoryRet><ListID>A</ListID></ItemNonInventoryRet></ItemQueryRs>
                </QBXMLMsgsRs></QBXML>";
            });
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(amount, Is.EqualTo(expected));
            Assert.That(OpportunityOrderValue.NetAmount(order, freight, kinds,
                _ => throw new InvalidOperationException("Item kind was already queried.")), Is.EqualTo(expected));
        }

        [TestCase(false, "-10.00", "7000.00")]
        [TestCase(true, "-143.00", "6860.00")]
        public void DiscountsAffectOnlyTheirShareOfIncludedSales(bool subtotal, string discount, string expected)
        {
            var order = new XElement("SalesOrderRet", Line("Tool", "7000.00"), Line("Freight", "150.00"));
            if (subtotal) order.Add(Line("Subtotal", "7150.00"));
            order.Add(Line("Discount", discount));
            var freight = OpportunityOrderValue.ExcludedItems(null);
            Assert.That(OpportunityOrderValue.NetAmount(order, freight, item =>
            {
                switch ((string)item.Element("FullName"))
                {
                    case "Subtotal": return "ItemSubtotalRet";
                    case "Discount": return "ItemDiscountRet";
                    default: return "ItemServiceRet";
                }
            }), Is.EqualTo(expected));
        }

        private static XElement Line(string name, string amount)
        {
            return new XElement("SalesOrderLineRet", new XElement("ItemRef", new XElement("FullName", name)),
                new XElement("Amount", amount));
        }
    }
}
