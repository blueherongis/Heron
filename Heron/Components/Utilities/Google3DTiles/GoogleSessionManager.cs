using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Heron.Utilities.Google3DTiles
{
    public static class GoogleSessionManager
    {
        private static string _cachedSession;
        private static DateTime _expiryTime;
        private static readonly object _lock = new object();

        // Google sessions typically last 3 hours
        private static readonly TimeSpan SessionDuration = TimeSpan.FromHours(3);

        public static string GetValidSession()
        {
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(_cachedSession) && DateTime.UtcNow < _expiryTime)
                {
                    return _cachedSession;
                }
                return null;
            }
        }

        public static void UpdateSession(string session)
        {
            if (string.IsNullOrEmpty(session)) return;
            lock (_lock)
            {
                _cachedSession = session;
                _expiryTime = DateTime.UtcNow.Add(SessionDuration);
            }
        }

        public static bool IsSessionValid => !string.IsNullOrEmpty(_cachedSession) && DateTime.UtcNow < _expiryTime;
    }
}
