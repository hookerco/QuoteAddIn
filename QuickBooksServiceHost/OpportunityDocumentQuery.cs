using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace QuickBooksServiceHost
{
    internal static class OpportunityDocumentQuery
    {
        internal static IEnumerable<XElement> ReadMatches(string xml, string type)
        {
            var response = XDocument.Parse(xml).Descendants(type + "QueryRs").Single();
            var matches = response.Elements(type + "Ret").ToArray();
            string status = (string)response.Attribute("statusCode");
            if (status == "0") return matches;
            if (status == "1" || (status == "500" && (string)response.Attribute("statusSeverity") == "Warn" && matches.Length == 0))
                return Enumerable.Empty<XElement>();
            throw new InvalidDataException("QuickBooks rejected the document lookup.");
        }
    }
}
