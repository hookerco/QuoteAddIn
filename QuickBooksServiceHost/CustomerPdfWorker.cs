using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using System.Text.RegularExpressions;

namespace QuickBooksServiceHost
{
    internal static class CustomerPdfWorker
    {
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        // Accept only the passive XLSX parts emitted by the Combined Quote writer.
        internal static void CheckWorkbook(byte[] content)
        {
            using (var zip = new ZipArchive(new MemoryStream(content, false), ZipArchiveMode.Read))
            {
                if (zip.Entries.Count > 80 || zip.Entries.Sum(e => e.Length) > 48L * 1024 * 1024)
                    throw new InvalidDataException();
                var names = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                {
                    var name = entry.FullName;
                    if (!names.Add(name) || !System.Text.RegularExpressions.Regex.IsMatch(name,
                        @"\A(?:\[Content_Types\]\.xml|_rels/\.rels|docProps/(?:app|core)\.xml|xl/(?:workbook\.xml|styles\.xml|sharedStrings\.xml|_rels/workbook\.xml\.rels|theme/theme1\.xml|worksheets/sheet1\.xml|worksheets/_rels/sheet1\.xml\.rels|drawings/(?:drawing1\.xml|_rels/drawing1\.xml\.rels)|media/image[0-9]+\.(?:png|jpeg|jpg)))\z"))
                        throw new InvalidDataException();
                    if (name == "xl/workbook.xml" || name == "[Content_Types].xml")
                        CheckWorkbookMetadata(entry);
                    if (name == "xl/worksheets/sheet1.xml")
                    {
                        using (var stream = entry.Open())
                        using (var reader = XmlReader.Create(stream))
                            while (reader.Read())
                                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "f")
                                    throw new InvalidDataException("Expected a values-only quote.");
                    }
                    if (name.EndsWith(".rels", StringComparison.Ordinal))
                    {
                        using (var stream = entry.Open())
                        using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
                            while (reader.Read())
                                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Relationship" &&
                                    (string.Equals(reader.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase)
                                     || (reader.GetAttribute("Target") ?? "").Contains(":")))
                                    throw new InvalidDataException();
                    }
                }
                if (!names.Contains("xl/worksheets/sheet1.xml") || !names.Contains("xl/workbook.xml") || !names.Contains("[Content_Types].xml")) throw new InvalidDataException();
            }
        }

        private static void CheckWorkbookMetadata(ZipArchiveEntry entry)
        {
            using (var stream = entry.Open())
            using (var reader = XmlReader.Create(stream))
            {
                var xml = XDocument.Load(reader);
                if (entry.FullName == "[Content_Types].xml")
                {
                    var workbooks = xml.Descendants().Where(e => (string)e.Attribute("PartName") == "/xl/workbook.xml");
                    if ((string)workbooks.Single().Attribute("ContentType") !=
                        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")
                        throw new InvalidDataException();
                    return;
                }
                var sheet = xml.Descendants().Single(e => e.Name.LocalName == "sheet");
                if ((string)sheet.Attribute("name") != "Combined Quote") throw new InvalidDataException();
                foreach (var range in xml.Descendants().Where(e => e.Name.LocalName == "definedName"))
                {
                    var name = (string)range.Attribute("name");
                    if (name != "_xlnm.Print_Area" && name != "KeepTogether") throw new InvalidDataException();
                    foreach (var reference in range.Value.Split(','))
                        if (!Regex.IsMatch(reference, @"\A'Combined Quote'!\$[A-Z]{1,3}\$\d+:\$[A-Z]{1,3}\$\d+\z"))
                            throw new InvalidDataException();
                }
            }
        }

        internal static void Run()
        {
            dynamic excel = null;
            try
            {
                excel = Activator.CreateInstance(Type.GetTypeFromProgID("Excel.Application", true));
                uint pid;
                GetWindowThreadProcessId(new IntPtr((int)excel.Hwnd), out pid);
                Console.WriteLine(pid);
                excel.Visible = false;
                excel.DisplayAlerts = false;
                excel.EnableEvents = false;
                excel.AutomationSecurity = 3; // msoAutomationSecurityForceDisable
                string dir;
                while ((dir = Console.ReadLine()) != null)
                {
                    Export(excel, System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(dir)));
                    Console.WriteLine("ready");
                }
            }
            catch (Exception ex)
            {
                // Fixed diagnostic fields only. COM messages can include workbook data.
                Console.Error.WriteLine("Customer PDF worker: " + ex.GetType().Name + " (" +
                    ex.HResult.ToString("X8") + ") " + string.Join(",", new System.Diagnostics.StackTrace(ex, true).GetFrames()
                        .Where(f => f.GetMethod().DeclaringType == typeof(CustomerPdfWorker))
                        .Select(f => f.GetMethod().Name + ":" + f.GetFileLineNumber())));
                Environment.ExitCode = 1;
            }
            finally
            {
                if ((object)excel != null)
                {
                    try { excel.Quit(); } catch (COMException) { }
                    Marshal.FinalReleaseComObject((object)excel);
                }
            }
        }

        private static void Export(dynamic excel, string dir)
        {
            dynamic books = excel.Workbooks;
            dynamic book = null, sheets = null, sheet = null;
            try
            {
                book = books.Open(Path.Combine(dir, "quote.xlsx"), UpdateLinks: 0, ReadOnly: true, AddToMru: false);
                sheets = book.Sheets;
                if (sheets.Count != 1) throw new InvalidDataException();
                sheet = sheets["Combined Quote"];
                ApplyPageBreaks(excel, sheet);
                sheet.ExportAsFixedFormat(0, Path.Combine(dir, "quote.pdf"));
            }
            finally
            {
                if ((object)sheet != null) Marshal.FinalReleaseComObject((object)sheet);
                if ((object)sheets != null) Marshal.FinalReleaseComObject((object)sheets);
                if ((object)book != null)
                {
                    try { book.Close(false); } finally { Marshal.FinalReleaseComObject((object)book); }
                }
                Marshal.FinalReleaseComObject((object)books);
                // Release temporary page-layout wrappers between jobs.
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        private static void ApplyPageBreaks(dynamic excel, dynamic sheet)
        {
            dynamic blocks;
            try { blocks = sheet.Range["KeepTogether"].Areas; }
            catch (COMException) { return; }
            sheet.Activate();
            excel.ActiveWindow.View = 2;
            for (int i = 1; i <= blocks.Count; i++)
            {
                dynamic block = blocks[i];
                int first = block.Row;
                int last = first + (int)block.Rows.Count - 1;
                dynamic breaks = sheet.HPageBreaks;
                bool alreadyStarts = false, splits = false;
                for (int j = 1; j <= breaks.Count; j++)
                {
                    int row = breaks[j].Location.Row;
                    if (row == first) alreadyStarts = true;
                    if (first < row && row <= last) splits = true;
                }
                if (!alreadyStarts && splits) breaks.Add(sheet.Rows[first]);
            }
        }
    }
}
