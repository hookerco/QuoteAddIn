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
        private const string FirstMarker = "WB-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string SecondMarker = "WB-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        [TestCase(true)]
        [TestCase(false)]
        public void FullAndPartialConversionsUseTheExactEstimateReceipt(bool includeFirstLine)
        {
            var order = XElement.Parse("<SalesOrderRet><TxnID>order</TxnID><LinkedTxn><TxnType>Estimate</TxnType>" +
                "<TxnID>estimate</TxnID></LinkedTxn><SalesOrderLineRet><Desc>Second tool</Desc></SalesOrderLineRet></SalesOrderRet>");
            if (includeFirstLine) order.AddFirst(new XElement("SalesOrderLineRet", new XElement("Desc", "First tool")));
            Func<string, string> key = id => QBRequestLibrary.QuickBooksTransactionKey.FromCanonicalPath(@"C:\Synthetic\One.qbw", id);
            var receipts = new Dictionary<string, string> { [key("estimate")] = FirstMarker };
            Func<string, string> noRead = _ => throw new InvalidOperationException("Unexpected estimate query");
            Assert.That(OpportunityDocumentQuery.MatchOrder(order, key, receipts, noRead), Is.EqualTo(FirstMarker));
            Assert.That(key("estimate"), Is.Not.EqualTo(
                QBRequestLibrary.QuickBooksTransactionKey.FromCanonicalPath(@"C:\Synthetic\Two.qbw", "estimate")));
            receipts[key("order")] = SecondMarker;
            Assert.That(OpportunityDocumentQuery.MatchOrder(order, key, receipts, noRead), Is.Null);
            order.Elements("LinkedTxn").Remove();
            Assert.That(OpportunityDocumentQuery.MatchOrder(order, key, receipts, noRead), Is.EqualTo(SecondMarker));
            receipts.Clear();
            Assert.That(OpportunityDocumentQuery.MatchOrder(order, key, receipts, noRead), Is.Null);
        }

        [Test]
        public void ConversionMemoRequiresOneExactEstimateForTheSameCustomerAndASendReceipt()
        {
            var order = new XElement("SalesOrderRet", new XElement("TxnID", "order"),
                new XElement("CustomerRef", new XElement("ListID", "sample-customer")),
                new XElement("Memo", "Estimate 001234:"));
            var estimate = new XElement("EstimateRet", new XElement("TxnID", "estimate"),
                new XElement("CustomerRef", new XElement("ListID", "sample-customer")),
                new XElement("RefNumber", "001234"));
            var response = new XElement("EstimateQueryRs", new XAttribute("requestID", "0"), new XAttribute("statusCode", "0"), estimate);
            Func<string, string> query = xml =>
            {
                Assert.That((string)XDocument.Parse(xml).Descendants("RefNumber").Single(), Is.EqualTo("001234"));
                return response.ToString();
            };
            var found = OpportunityDocumentQuery.MemoEstimateIds(new[] { order }, query);
            Assert.That(found[order], Is.EqualTo("estimate"));
            var receipts = new Dictionary<string, string>();
            Assert.That(OpportunityDocumentQuery.MatchOrder(order, id => id, receipts, null, found[order]), Is.Null);
            receipts["estimate"] = FirstMarker;
            Assert.That(OpportunityDocumentQuery.MatchOrder(order, id => id, receipts, null, found[order]), Is.EqualTo(FirstMarker));
            receipts["order"] = SecondMarker;
            Assert.That(OpportunityDocumentQuery.MatchOrder(order, id => id, receipts, null, found[order]), Is.EqualTo(SecondMarker));
            response.Add(new XElement(estimate));
            Assert.That(OpportunityDocumentQuery.MemoEstimateIds(new[] { order }, query), Is.Empty);
            response.Elements().Last().Remove();
            estimate.Element("CustomerRef").Element("ListID").Value = "different-customer";
            Assert.That(OpportunityDocumentQuery.MemoEstimateIds(new[] { order }, query), Is.Empty);
            estimate.Element("CustomerRef").Element("ListID").Value = "sample-customer";
            estimate.Element("RefNumber").Value = "1234";
            Assert.That(OpportunityDocumentQuery.MemoEstimateIds(new[] { order }, query), Is.Empty);
        }

        [Test]
        public void UnrelatedMissingEstimateDoesNotBlockAReceiptedEstimateInTheSamePage()
        {
            var orders = new[] { "111", "222" }.Select(r => new XElement("SalesOrderRet",
                new XElement("CustomerRef", new XElement("ListID", "customer")),
                new XElement("Memo", "Estimate " + r + ":"))).ToArray();
            var result = OpportunityDocumentQuery.MemoEstimateIds(orders, xml =>
            {
                var batch = XDocument.Parse(xml).Descendants("QBXMLMsgsRq").Single();
                Assert.That((string)batch.Attribute("onError"), Is.EqualTo("continueOnError"));
                Assert.That(batch.Elements("EstimateQueryRq").Select(q => (string)q.Element("RefNumber")),
                    Is.EqualTo(new[] { "111", "222" }));
                return "<QBXMLMsgsRs><EstimateQueryRs requestID='0' statusCode='500' statusSeverity='Warn'/>" +
                    "<EstimateQueryRs requestID='1' statusCode='0'><EstimateRet><TxnID>saved</TxnID>" +
                    "<CustomerRef><ListID>customer</ListID></CustomerRef><RefNumber>222</RefNumber>" +
                    "</EstimateRet></EstimateQueryRs></QBXMLMsgsRs>";
            });
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[orders[1]], Is.EqualTo("saved"));
        }

        [TestCase("")]
        [TestCase("Estimate 123: ")]
        [TestCase("Estimate 123")]
        [TestCase("Estimate 123: edited")]
        [TestCase("Estimate 123:\n")]
        public void UnrecognizedMemoDoesNotStartAnEstimateLookup(string memo)
        {
            var order = new XElement("SalesOrderRet", new XElement("CustomerRef", new XElement("ListID", "customer")),
                new XElement("Memo", memo));
            Assert.That(OpportunityDocumentQuery.MemoEstimateIds(new[] { order },
                _ => throw new AssertionException("Unexpected lookup")), Is.Empty);
        }

        [Test]
        public void PartialOrderFindsTheMarkerOnItsExactLinkedEstimate()
        {
            var order = XElement.Parse("<SalesOrderRet><LinkedTxn><TxnID>invoice</TxnID><TxnType>Invoice</TxnType></LinkedTxn>" +
                "<LinkedTxn><TxnID>estimate</TxnID><TxnType>Estimate</TxnType></LinkedTxn>" +
                "<SalesOrderLineRet><Desc>Remaining tool</Desc></SalesOrderLineRet></SalesOrderRet>");
            string marker = OpportunityDocumentQuery.OrderMarker(order, xml =>
            {
                var query = XDocument.Parse(xml).Descendants("EstimateQueryRq").Single();
                Assert.That((string)query.Element("TxnID"), Is.EqualTo("estimate"));
                Assert.That((string)query.Element("IncludeLineItems"), Is.EqualTo("true"));
                return "<QBXML><EstimateQueryRs statusCode='0'><EstimateRet><TxnID>estimate</TxnID>" +
                    "<EstimateLineGroupRet><EstimateLineRet><Desc>Original tool | " + FirstMarker +
                    "</Desc></EstimateLineRet></EstimateLineGroupRet></EstimateRet></EstimateQueryRs></QBXML>";
            });
            Assert.That(marker, Is.EqualTo(FirstMarker));
        }

        [Test]
        public void NeverGuessesBetweenOrdersOrEstimates()
        {
            var order = XElement.Parse("<SalesOrderRet><LinkedTxn><TxnID>one</TxnID><TxnType>Estimate</TxnType></LinkedTxn></SalesOrderRet>");
            Assert.That(OpportunityDocumentQuery.OrderMarker(order, _ =>
                "<QBXML><EstimateQueryRs statusCode='0'><EstimateRet><TxnID>other</TxnID><Memo>" +
                FirstMarker + "</Memo></EstimateRet></EstimateQueryRs></QBXML>"), Is.Null);
            order.Add(new XElement("LinkedTxn", new XElement("TxnID", "two"), new XElement("TxnType", "Estimate")));
            Func<string, string> noLookup = _ => throw new InvalidOperationException("Unexpected estimate lookup");
            Assert.That(OpportunityDocumentQuery.OrderMarker(order, noLookup), Is.Null);
            order.Add(new XElement("SalesOrderLineRet", new XElement("Desc", FirstMarker)));
            Assert.That(OpportunityDocumentQuery.OrderMarker(order, noLookup), Is.EqualTo(FirstMarker));
            order.Add(new XElement("Memo", SecondMarker));
            Assert.That(OpportunityDocumentQuery.OrderMarker(order, noLookup), Is.Null);
        }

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
