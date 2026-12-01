using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace GroqVoice;

/// <summary>
/// The one thread everything clipboard-related runs on.
///
/// Clipboard calls need an STA thread, and each one used to get a fresh thread.
/// That leaked: WinForms files every thread that touches the clipboard in a static
/// table, together with a duplicated thread handle, and only takes it out again when
/// that thread's message loop ends — which a throwaway thread never has. Measured:
/// two table entries and ~3 handles left behind per dictation, 3,500 handles after
/// twelve days of uptime.
///
/// The thread pumps window messages while it waits for work. After a copy, OLE's
/// clipboard window on this thread is the clipboard owner, and when another program
/// empties the clipboard Windows sends that window a message it has to answer.
/// </summary>
internal static class StaThread
{
    private static readonly ConcurrentQueue<Action> _work = new();
    private static readonly AutoResetEvent _wake = new(false);
    private static readonly Thread _thread = StartThread();

    /// <summary>Runs <paramref name="action"/> on the clipboard thread and waits for it.</summary>
    public static void Run(Action action)
    {
        if (Thread.CurrentThread == _thread) { action(); return; }

        Exception? error = null;
        using var done = new ManualResetEventSlim();
        _work.Enqueue(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { done.Set(); }
        });
        _wake.Set();
        done.Wait();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static Thread StartThread()
    {
        var t = new Thread(Pump) { IsBackground = true, Name = "GroqVoice clipboard" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return t;
    }

    private static void Pump()
    {
        var wake = new[] { _wake.SafeWaitHandle.DangerousGetHandle() };
        while (true)
        {
            // Returns for queued work or for any message to this thread's windows.
            MsgWaitForMultipleObjectsEx(1, wake, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            while (_work.TryDequeue(out var job)) job();
        }
    }

    private const uint INFINITE = 0xFFFFFFFF;
    private const uint QS_ALLINPUT = 0x04FF;
    private const uint MWMO_INPUTAVAILABLE = 0x0004;
    private const uint PM_REMOVE = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX, ptY;
        public uint lPrivate;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint MsgWaitForMultipleObjectsEx(uint nCount, IntPtr[] pHandles, uint dwMilliseconds,
                                                           uint dwWakeMask, uint dwFlags);
    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);
}
