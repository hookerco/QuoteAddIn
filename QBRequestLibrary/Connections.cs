using System;
using Interop.QBFC14;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace QBRequestLibrary
{
    /**
	 * <summary>Class <c>Connection</c> is a simplification of a QuickBooks connection and session</summary>
	 * <remarks>***May add request and response abstractions in future***</remarks>
	 */
    public class Connection : IDisposable
    {
        private bool sessionBegun = false;
        private bool connectionOpen = false;
        private IQBSessionManager internalManager;
        private QuickBooksSessionGate sessionGate;
        private ENOpenMode userMode = ENOpenMode.omDontCare;

        /**
		 * <summary>Property <c>sessionManager</c> is a read-only instance
		 * of a QBSessionManager</summary>
		 */
        public IQBSessionManager SessionManager
        {
            get { return internalManager; }
        }

        public string CurrentCompanyFileName { get; private set; } = string.Empty;

        public string TransactionKey(string id)
        {
            if (string.IsNullOrWhiteSpace(CurrentCompanyFileName) || string.IsNullOrWhiteSpace(id)) return null;
            return QuickBooksTransactionKey.FromCanonicalPath(QuickBooksTransactionKey.CompanyPath(CurrentCompanyFileName), id);
        }

        public static string FingerprintCompanyFileName(string companyFileName)
        {
            if (string.IsNullOrWhiteSpace(companyFileName))
            {
                throw new ArgumentException("A company filename is required.", nameof(companyFileName));
            }

            string normalized = Path.GetFullPath(companyFileName.Trim())
                .Replace('/', '\\')
                .TrimEnd('\\')
                .ToUpperInvariant();
            using (SHA256 sha256 = SHA256.Create())
            {
                byte[] hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(normalized));
                var fingerprint = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash)
                {
                    fingerprint.Append(value.ToString("x2"));
                }
                return fingerprint.ToString();
            }
        }

        /**
		 * <summary>Method <c>setUserMode</c> sets userMode </summary>
		 * <remarks> Not caps sensitive, "single" = Single User Mode, "multi" = Multi User Mode </remarks>
		 */
        public void SetUserMode(string mode)
        {
            mode = mode.ToLower();
            if (mode == "single" || mode == "s")
            {
                userMode = ENOpenMode.omSingleUser;
            }
            else if (mode == "multi" || mode == "m")
            {
                userMode = ENOpenMode.omMultiUser;
            }
            else
            {
                userMode = ENOpenMode.omDontCare;
            }
        }

        /**
		 * <summary>Property <c>File</c> is the current QuickBooks company file</summary>
		 */
        public string File { get; set; } = string.Empty;

        /**
		 * <summary>This method opens the connection and begins the session.</summary>
		 */
        public bool Open()
        {
            if (sessionBegun) return true;
            sessionGate = QuickBooksSessionGate.Enter();

            try
            {
                internalManager = CreateSessionManager();
                internalManager.OpenConnection("", "Proto-CAM QB Library");
                connectionOpen = true;
                internalManager.BeginSession(File, userMode);
                sessionBegun = true;
                CurrentCompanyFileName = internalManager.GetCurrentCompanyFileName();

                return true;
            }

            catch (Exception ex)
            { // Cleanly close session and connection 
                SafeClose();
                throw new ConnectionException("Could not begin QuickBooks session", ex);
            }
        }

        protected virtual IQBSessionManager CreateSessionManager()
        {
            return new QBSessionManager();
        }

        /**
		 * <summary>This method ends session and closes connection if applicable.</summary>
		 */
        public void Close()
        {
            SafeClose();
        }

        private void SafeClose()
        {
            try
            {
                if (sessionBegun)
                {
                    sessionBegun = false;
                    internalManager.EndSession();
                }
            }
            finally
            {
                try
                {
                    if (connectionOpen)
                    {
                        connectionOpen = false;
                        internalManager.CloseConnection();
                    }
                }
                finally
                {
                    sessionGate?.Dispose();
                    sessionGate = null;
                }
            }
        }

        // QBFC sessions must close on their owning thread, not the GC finalizer thread.
        public void Dispose()
        {
            Close();
        }

        public class ConnectionException : Exception
        {
            public ConnectionException(string message = "Could not begin session") : base(message) { }

            public ConnectionException(string message, Exception innerException)
                : base(message, innerException) { }
        }
    }
}
