using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

namespace QuickBooksServiceHost
{
    // A private child owns its Excel instance. Only the render call is serialized;
    // Save As and user interaction stay outside this process and lock.
    internal sealed class CustomerPdfRenderer : IDisposable
    {
        private readonly object gate = new object();
        private readonly Timer idle;
        private long lastUse;
        private Process worker;
        private Process excel;
        private bool disposed;

        internal CustomerPdfRenderer()
        {
            idle = new Timer(OnIdle, null, Timeout.Infinite, Timeout.Infinite);
        }

        internal byte[] Render(byte[] workbook)
        {
            CustomerPdfWorker.CheckWorkbook(workbook);
            if (!Monitor.TryEnter(gate, 5000)) throw new TimeoutException();
            try
            {
                if (disposed) throw new ObjectDisposedException(nameof(CustomerPdfRenderer));
                string dir = Path.Combine(Path.GetTempPath(), "WorkbenchPdf-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var input = Path.Combine(dir, "quote.xlsx");
                var output = Path.Combine(dir, "quote.pdf");
                try
                {
                    File.WriteAllBytes(input, workbook);
                    if (worker == null) Start();
                    worker.StandardInput.WriteLine(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(dir)));
                    if (ReadReply(15000) != "ready") throw new IOException("PDF conversion failed.");
                    var data = File.ReadAllBytes(output);
                    if (data.Length < 5 || System.Text.Encoding.ASCII.GetString(data,0,5) != "%PDF-")
                        throw new InvalidDataException();
                    return data;
                }
                catch
                {
                    Stop(false);
                    throw;
                }
                finally
                {
                    try { File.Delete(output); File.Delete(input); Directory.Delete(dir); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    if (worker != null)
                    {
                        lastUse = Stopwatch.GetTimestamp();
                        idle.Change(60000, Timeout.Infinite);
                    }
                }
            }
            finally { Monitor.Exit(gate); }
        }

        private void Start()
        {
            var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--customer-pdf-worker")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            worker = Process.Start(start);
            if (!int.TryParse(ReadReply(18000), out int pid)) throw new IOException("Excel did not start.");
            var candidate = Process.GetProcessById(pid);
            try
            {
                // Pin the handle and verify this privately created Excel before retaining it.
                var handle = candidate.Handle;
                if (!candidate.ProcessName.Equals("EXCEL", StringComparison.OrdinalIgnoreCase)
                    || candidate.StartTime.ToUniversalTime() < worker.StartTime.ToUniversalTime()
                    || candidate.SessionId != worker.SessionId)
                    throw new IOException("Could not identify the exporter's Excel instance.");
                excel = candidate;
            }
            catch { candidate.Dispose(); throw; }
        }

        private string ReadReply(int timeout)
        {
            var reply = worker.StandardOutput.ReadLineAsync();
            if (!reply.Wait(timeout)) throw new TimeoutException();
            return reply.Result;
        }

        private void OnIdle(object unused)
        {
            lock (gate)
            {
                if (worker == null || disposed) return;
                var remaining = 60000 - (Stopwatch.GetTimestamp() - lastUse) * 1000.0 / Stopwatch.Frequency;
                if (remaining > 0) idle.Change((int)Math.Ceiling(remaining), Timeout.Infinite);
                else Stop(true);
            }
        }

        private static void End(Process process)
        {
            if (process == null) return;
            try { if (!process.HasExited) { process.Kill(); process.WaitForExit(3000); } }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private void Stop(bool graceful)
        {
            try
            {
                if (worker == null) return;
                if (graceful && !worker.HasExited)
                {
                    try { worker.StandardInput.Close(); }
                    catch (IOException) { }
                    worker.WaitForExit(4000);
                }
            }
            finally
            {
                try { End(excel); }
                finally
                {
                    try { End(worker); }
                    finally
                    {
                        excel?.Dispose(); excel = null;
                        worker?.Dispose(); worker = null;
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                idle.Dispose();
                Stop(true);
            }
        }
    }
}
