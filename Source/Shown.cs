using System;

namespace GoneToPlaid
{
    // A path as it is shown or written to the log: without the name of the Windows account, because players send their logs to others.
    public static class Shown
    {
        public static string Path(string p) { try { string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); if (!string.IsNullOrEmpty(home) && p != null && p.StartsWith(home, StringComparison.OrdinalIgnoreCase)) return "%USERPROFILE%" + p.Substring(home.Length); } catch { } return p; }
    }
}
