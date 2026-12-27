// ============================================================================
// Debug.cs
// ----------------------------------------------------------------------------
// Global debug flag + wrapper. When Dbg.DebugEnabled is false (default),
// Info/Warn are silenced. Errors always log.
//
// Toggle at runtime using the F10 key
//     Dbg.DebugEnabled = true;
// ============================================================================

namespace AutoLevel
{
    public static class Dbg
    {
        public static bool DebugEnabled = false;

        public static void Info(string msg)
        {
            if (DebugEnabled)
                Plugin.Log.LogInfo(msg);
        }

        public static void Warn(string msg)
        {
            if (DebugEnabled)
                Plugin.Log.LogWarning(msg);
        }

        public static void Error(string msg)
        {
            Plugin.Log.LogError(msg); // errors always log
        }
    }
}
