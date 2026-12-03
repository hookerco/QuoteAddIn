using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace QBRequestLibrary
{
    public static class QuickBooksTransactionKey
    {
        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetGetConnection(string drive, StringBuilder remote, ref int length);

        public static string CompanyPath(string path)
        {
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return full;
            string root = Path.GetPathRoot(full);
            int length = 512;
            var remote = new StringBuilder(length);
            int result = WNetGetConnection(root.Substring(0, 2), remote, ref length);
            if (result == 234)
            {
                remote = new StringBuilder(length);
                result = WNetGetConnection(root.Substring(0, 2), remote, ref length);
            }
            return result == 0 ? Path.Combine(remote.ToString(), full.Substring(root.Length)) : full;
        }

        public static string FromCanonicalPath(string company, string transactionId)
        {
            if (string.IsNullOrWhiteSpace(transactionId)) return null;
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(
                    company.ToUpperInvariant() + "|" + transactionId))).Replace("-", "").ToLowerInvariant();
        }
    }
}
