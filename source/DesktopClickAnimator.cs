using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

internal sealed class DesktopClickAnimator : IDisposable
{
    private enum Motion { Idle, Pressing, Holding, Dragging, Releasing }
    private const int FrameCount = 10;
    private readonly CursorPreferences prefs;
    private readonly VectorCursorDocument document;
    private readonly Action<Exception> failure;
    private readonly Action<int> applyFrame;
    private readonly bool testOnly;
    private readonly Timer timer;
    private readonly MouseInputWindow inputWindow;
    private readonly Cursor[][] frames;
    private Motion motion;
    private double elapsed;
    private double currentScale = 1;
    private double transitionStart = 1;
    private readonly Stopwatch clock = new Stopwatch();
    private bool running, leftDown, dragPending;
    private int applied = -1;
    private bool modified;
    private bool disposed;
    private bool releaseQueued;
    internal int CurrentFrame { get { return applied < 0 ? 0 : applied; } }
    internal double CurrentScale { get { return currentScale; } }
    internal bool TimerRunning { get { return running; } }

    public DesktopClickAnimator(CursorPreferences prefs, VectorCursorDocument document, int size, Action<Exception> failure)
    {
        if (prefs == null) throw new ArgumentNullException("prefs");
        if (document == null) throw new ArgumentNullException("document");
        this.prefs = prefs;
        this.document = document;
        this.failure = failure;
        frames = new Cursor[CursorRoleCatalog.All.Length][];
        try
        {
            BuildFrames(size);
            timer = new Timer { Interval = 16 };
            timer.Tick += TimerTick;
            inputWindow = new MouseInputWindow(this);
        }
        catch { Cleanup(); throw; }
    }

    internal DesktopClickAnimator(Action<int> applyFrame)
    {
        if (applyFrame == null) throw new ArgumentNullException("applyFrame");
        this.applyFrame = applyFrame;
        testOnly = true;
    }

    private void BuildFrames(int size)
    {
        for (int r = 0; r < CursorRoleCatalog.All.Length; r++)
        {
            CursorRoleDefinition role = CursorRoleCatalog.All[r];
            if (role.Ocr == 0 || role.IsAnimated) continue;
            frames[r] = new Cursor[FrameCount];
            string originalPath = CursorScheme.GetAppliedCursorPath(role.Name);
            byte[] original = originalPath == null ? null : File.ReadAllBytes(originalPath);
            for (int i = 0; i < FrameCount; i++)
            {
                double scale = 1.0 - .14 * i / 9.0;
                // Animate the applied resource, not a separately regenerated
                // approximation: the original black/white set has different
                // dimensions from the editable template's rendered defaults.
                byte[] data = original != null ? VectorCursorRenderer.ScaleCursor(original, size, scale)
                    : document.Renderer.CreateCursor(role.Name, prefs.Fill, prefs.Edge, scale, 0, prefs.GetGeometry(role.Name));
                frames[r][i] = SettingsForm.CreateLocalCursor(data, size);
            }
        }
    }

    internal void HandleInput(ushort flags, bool moved)
    {
        if (disposed) return;
        if ((flags & 0x0001) != 0)
        {
            leftDown = true;
            releaseQueued = dragPending = false;
            Transition(Motion.Pressing);
        }
        if ((flags & 0x0002) != 0)
        {
            leftDown = false;
            if (motion == Motion.Pressing) releaseQueued = true;
            else if (motion == Motion.Holding || motion == Motion.Dragging) Transition(Motion.Releasing);
        }
        if (moved && leftDown && (flags & 1) == 0)
        {
            if (motion == Motion.Pressing) dragPending = true;
            else if (motion == Motion.Holding) Transition(Motion.Dragging);
        }
    }

    private void Transition(Motion next)
    {
        motion = next;
        elapsed = 0;
        transitionStart = currentScale;
        running = true;
        clock.Restart();
        if (timer != null) timer.Start();
    }

    internal void Advance(double elapsedMilliseconds)
    {
        if (disposed || !running) return;
        elapsed += Math.Max(0, elapsedMilliseconds);
        double target;
        double duration;
        if (motion == Motion.Pressing) { target = .86; duration = 132; }
        else if (motion == Motion.Dragging) { target = .92; duration = 100; }
        else if (motion == Motion.Releasing) { target = 1; duration = 148; }
        else return;
        double t = Math.Min(1, elapsed / duration);
        double eased = t * t * (3 - 2 * t);
        double scale = transitionStart + (target - transitionStart) * eased;
        currentScale = scale;
        int frame = (int)Math.Round(Math.Max(0, Math.Min(9, (1 - scale) / .14 * 9)));
        if (frame != applied) { applied = frame; if (testOnly) applyFrame(frame); else Apply(frame); }
        if (t >= 1)
        {
            if (motion == Motion.Pressing)
            {
                if (releaseQueued) { releaseQueued = false; Transition(Motion.Releasing); }
                else if (dragPending) { dragPending = false; Transition(Motion.Dragging); }
                else { motion = Motion.Holding; StopTimer(); }
            }
            else if (motion == Motion.Dragging) StopTimer();
            else { motion = Motion.Idle; currentScale = 1; StopTimer(); }
        }
    }

    private void TimerTick(object sender, EventArgs e)
    {
        double delta = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        try { Advance(delta); } catch (Exception error) { Cleanup(error); }
    }
    private void StopTimer() { running = false; clock.Stop(); if (timer != null) timer.Stop(); }

    private void Apply(int index)
    {
        modified = true;
        foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
        {
            if (role.Ocr == 0 || role.IsAnimated) continue;
            int roleIndex = Array.IndexOf(CursorRoleCatalog.All, role);
            Cursor cursor = frames[roleIndex][index];
            IntPtr copy = CopyIcon(cursor.Handle);
            if (copy == IntPtr.Zero) throw new InvalidOperationException("复制系统指针失败。");
            if (!SetSystemCursor(copy, role.Ocr)) { DestroyCursor(copy); throw new InvalidOperationException("设置系统指针失败。"); }
        }
    }

    private void Cleanup(Exception error = null)
    {
        if (disposed) return; disposed = true;
        running = false;
        if (timer != null) { timer.Stop(); timer.Dispose(); }
        if (inputWindow != null) { try { inputWindow.Dispose(); } catch (Exception inputError) { error = error == null ? inputError : new AggregateException(error, inputError); } }
        Exception restoreError = null;
        if (modified) { try { Native.ReloadSystemCursors(); } catch (Exception restoration) { restoreError = restoration; } }
        if (frames != null) foreach (Cursor[] set in frames) if (set != null) foreach (Cursor c in set) SettingsForm.DisposeLocalCursor(c);
        if (error != null && failure != null) failure(restoreError == null ? error : new AggregateException(error, restoreError));
        else if (restoreError != null && failure != null) failure(restoreError);
    }
    public void Dispose() { Cleanup(); }

    internal static int CurrentCursorSize()
    {
        IntPtr h = LoadCursor(IntPtr.Zero, new IntPtr(32512)); ICONINFO info;
        if (h != IntPtr.Zero && GetIconInfo(h, out info))
        {
            try { BITMAP b; if (GetObject(info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask, Marshal.SizeOf(typeof(BITMAP)), out b) != 0) return b.bmWidth; }
            finally { if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask); if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor); }
        }
        return 32;
    }

    private sealed class MouseInputWindow : IDisposable
    {
        private readonly DesktopClickAnimator owner;
        private readonly MouseProcedure callback;
        private readonly SynchronizationContext context;
        private readonly Thread worker;
        private readonly ManualResetEventSlim ready = new ManualResetEventSlim(false);
        private readonly SendOrPostCallback deliverInput, deliverFailure;
        private readonly bool installHook;
        private Exception startupError;
        private uint workerId;
        private int stopped, disposeRequested;
        private bool buttonDown, movedSinceDown;
        private IntPtr hook;
        public MouseInputWindow(DesktopClickAnimator owner) : this(owner, !owner.testOnly) { }
        public MouseInputWindow(DesktopClickAnimator owner, bool installHook)
        {
            this.owner = owner;
            this.installHook = installHook;
            callback = OnMouse;
            context = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            deliverInput = delegate(object value)
            {
                if (Volatile.Read(ref stopped) != 0 || owner.disposed) return;
                ushort flags = (ushort)value;
                owner.HandleInput(flags, flags == 0);
            };
            deliverFailure = delegate(object value) { if (!owner.disposed) owner.Cleanup((Exception)value); };
            worker = new Thread(Run) { IsBackground = true, Name = "DesktopClickAnimator mouse hook" };
            try { worker.Start(); } catch { ready.Dispose(); throw; }
            ready.Wait();
            if (startupError != null)
            {
                worker.Join();
                ready.Dispose();
                throw new InvalidOperationException("无法启动点击反馈。", startupError);
            }
        }
        private void Run()
        {
            bool signalled = false;
            try
            {
                workerId = GetCurrentThreadId();
                MSG message;
                // Force queue creation before the constructor can request stop.
                PeekMessage(out message, IntPtr.Zero, 0, 0, 0);
                if (installHook)
                {
                    hook = SetWindowsHookEx(14, callback, GetModuleHandle(null), 0);
                    if (hook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法启动鼠标监听。");
                }
                signalled = true;
                ready.Set();
                while (Volatile.Read(ref stopped) == 0)
                {
                    int result = GetMessage(out message, IntPtr.Zero, 0, 0);
                    if (result == -1) throw new Win32Exception(Marshal.GetLastWin32Error(), "鼠标消息循环失败。");
                    if (result == 0)
                    {
                        if (Volatile.Read(ref stopped) == 0) throw new InvalidOperationException("鼠标监听意外停止。");
                        break;
                    }
                }
            }
            catch (Exception error)
            {
                if (!signalled) startupError = error;
                else ReportFailure(error);
            }
            finally
            {
                Interlocked.Exchange(ref stopped, 1);
                IntPtr installed = Interlocked.Exchange(ref hook, IntPtr.Zero);
                if (installed != IntPtr.Zero) UnhookWindowsHookEx(installed);
                if (!signalled) ready.Set();
            }
        }
        private void ProcessMouseMessage(int type)
        {
            if (Volatile.Read(ref stopped) != 0) return;
            // The observer owns this state. One movement per press is enough
            // to enter the existing drag transition; no coordinates are read.
            if (type == 0x0201)
            {
                buttonDown = true; movedSinceDown = false;
                context.Post(deliverInput, (ushort)1);
            }
            else if (type == 0x0202)
            {
                buttonDown = false; movedSinceDown = false;
                context.Post(deliverInput, (ushort)2);
            }
            else if (type == 0x0200 && buttonDown && !movedSinceDown)
            {
                movedSinceDown = true;
                context.Post(deliverInput, (ushort)0);
            }
        }
        private void ReportFailure(Exception error)
        {
            try { context.Post(deliverFailure, error); }
            catch (Exception dispatchError) { Debug.WriteLine(dispatchError); }
        }
        private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
        {
            try
            {
                if (code >= 0) ProcessMouseMessage(message.ToInt32());
            }
            catch (Exception error)
            {
                Interlocked.Exchange(ref stopped, 1);
                ReportFailure(error);
                PostThreadMessage(workerId, 0x0012, IntPtr.Zero, IntPtr.Zero);
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposeRequested, 1) != 0) return;
            Interlocked.Exchange(ref stopped, 1);
            IntPtr installed = Interlocked.Exchange(ref hook, IntPtr.Zero);
            if (installed != IntPtr.Zero) UnhookWindowsHookEx(installed);
            if (worker != null && worker.ManagedThreadId != Thread.CurrentThread.ManagedThreadId)
            {
                PostThreadMessage(workerId, 0x0012, IntPtr.Zero, IntPtr.Zero);
                if (!worker.Join(2000)) throw new InvalidOperationException("无法停止点击反馈线程。");
            }
            ready.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public short bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    [StructLayout(LayoutKind.Sequential)] private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public UIntPtr wParam; public IntPtr lParam; public uint time; public POINT point; public uint lPrivate; }
    private delegate IntPtr MouseProcedure(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int type, MouseProcedure callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostThreadMessage(uint thread, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string module);
    [DllImport("user32.dll")] private static extern bool SetSystemCursor(IntPtr h, uint id);
    [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr h);
    [DllImport("user32.dll")] private static extern bool DestroyCursor(IntPtr h);
    [DllImport("user32.dll", EntryPoint = "LoadCursorW")] private static extern IntPtr LoadCursor(IntPtr h, IntPtr id);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr h, out ICONINFO i);
    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int c, out BITMAP b);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
}
