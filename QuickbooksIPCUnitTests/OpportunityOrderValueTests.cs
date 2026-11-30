using System;
using System.Xml.Linq;
using NUnit.Framework;
using QuickBooksServiceHost;

namespace QuickBooksIPCUnitTests
{
    [TestFixture]
    public class OpportunityOrderValueTests
    {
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
