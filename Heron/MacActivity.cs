// Keeps macOS from slowing Rhino down while Heron works in the background.
//
// When Rhino is not the app in front (or the screen is locked), macOS "App Nap" lowers its priority to the lowest level,
// and work on Heron's background threads can run 20-30 times slower: a 2.5-million-point Decimate Topography took about
// 2 minutes instead of 5 seconds.  An app tells macOS it is busy on the user's behalf with
// [NSProcessInfo beginActivityWithOptions:reason:], and ends that with endActivity: once done.  There is no .NET call for
// this, so the Objective-C runtime is called directly.  On Windows, and if anything goes wrong, this does nothing.

using System;
using System.Runtime.InteropServices;

namespace Heron
{
    internal sealed class MacActivity : IDisposable
    {
        private const string ObjC = "/usr/lib/libobjc.dylib";

        [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
        [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, ulong options, IntPtr reason);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")]
        private static extern IntPtr SendString(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

        // NSActivityUserInitiatedAllowingIdleSystemSleep: work the user asked for, but the Mac may still go to sleep when idle
        private const ulong UserInitiatedAllowingSleep = 0x00FFFFFFUL & ~(1UL << 20);

        private IntPtr _token;

        /// <summary>Starts an activity (macOS only).  Dispose it when the work is done.</summary>
        public MacActivity(string reason)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return;
            try
            {
                IntPtr info = Send(objc_getClass("NSProcessInfo"), sel_registerName("processInfo"));
                IntPtr text = SendString(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), reason);
                IntPtr token = Send(info, sel_registerName("beginActivityWithOptions:reason:"), UserInitiatedAllowingSleep, text);
                if (token != IntPtr.Zero) _token = Send(token, sel_registerName("retain")); // keep it until Dispose
            }
            catch { _token = IntPtr.Zero; } // not worth failing the work over
        }

        public void Dispose()
        {
            if (_token == IntPtr.Zero) return;
            try
            {
                IntPtr info = Send(objc_getClass("NSProcessInfo"), sel_registerName("processInfo"));
                Send(info, sel_registerName("endActivity:"), _token);
                Send(_token, sel_registerName("release"));
            }
            catch { }
            _token = IntPtr.Zero;
        }
    }
}
