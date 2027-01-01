using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

internal static class Program
{
    private const string ExitEventName = @"Local\CodexCursorMelodyPinkExit";
    private const string ExitCompleteEventName = @"Local\CodexCursorMelodyPinkExitComplete";
    private const string SettingsEventName = @"Local\CodexCursorMelodyPinkSettings";
    private const string LegacyExitEventName = @"Local\CodexCursorNoGlowExit";
    private const string MutexName = @"Local\CodexCursorMelodyPinkNative";
    private static Mutex instanceMutex;

    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        if (args.Length == 2 && args[0] == "--render-preview") { RenderSettingsPreview(args[1]); return; }
        if (args.Length == 1 && (args[0] == "--register-startup" || args[0] == "--unregister-startup"))
        {
            try { CursorPreferences.SetStartup(args[0] == "--register-startup"); }
            catch (Exception error) { Environment.ExitCode = 1; Console.Error.WriteLine(error); }
            return;
        }
        if (Array.Exists(args, delegate(string value) { return value == "--uninstall"; }))
        {
            try { StopAndUninstall(); }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                if (!Array.Exists(args, delegate(string value) { return value == "--quiet"; }))
                    MessageBox.Show("无法安全恢复或卸载鼠标程序。\n\n" + error.Message, "卸载没有完成", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return;
        }
        bool enableStartup = Array.Exists(args, delegate(string value) { return value == "--startup"; });
        bool background = Array.Exists(args, delegate(string value) { return value == "--background"; });
        bool showSettings = (!enableStartup && !background) || Array.Exists(args, delegate(string value) { return value == "--settings"; });
        string missingAsset;
        if (!CursorScheme.ValidateAssets(out missingAsset))
        {
            MessageBox.Show("光标资源不完整：\n" + missingAsset + "\n\n请重新解压完整文件夹。", "Pointerworks", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        // Explicit registration is independent from activating a cursor scheme,
        // and must also work when an instance already owns the runtime mutex.
        if (enableStartup)
        {
            try { CursorPreferences.SetStartup(true); }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                MessageBox.Show("登录启动设置失败。鼠标方案未更改。\n\n" + error.Message, "Pointerworks", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }
        bool created;
        instanceMutex = new Mutex(true, MutexName, out created);
        if (!created)
        {
            if (showSettings)
                try { using (var settingsEvent = EventWaitHandle.OpenExisting(SettingsEventName)) settingsEvent.Set(); } catch { }
            return;
        }
        Application.SetCompatibleTextRenderingDefault(false);
        using (var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName))
        using (var exitComplete = new EventWaitHandle(false, EventResetMode.AutoReset, ExitCompleteEventName))
        using (var settingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, SettingsEventName))
        {
            CursorPreferences startupPreferences = null;
            bool activationAttempted = false;
            try
            {
                CursorPreferences preferences = startupPreferences = CursorPreferences.Load();
                if (enableStartup && !preferences.Enabled) showSettings = true;
                if (!showSettings)
                {
                    if (!preferences.Enabled) return;
                    // Reject missing/corrupt applied metadata before stopping a
                    // legacy runtime or entering the activation rollback path.
                    CursorScheme.ReadVectorDocument(preferences.VectorFingerprint);
                    try { StopLegacyInstance(); }
                    catch (Exception error)
                    {
                        Environment.ExitCode = 1;
                        MessageBox.Show(error.Message, "Pointerworks 未启动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    activationAttempted = true;
                    CursorScheme.InstallAndActivate(preferences);
                }
                exitEvent.Reset(); exitComplete.Reset(); settingsEvent.Reset();
                using (var context = new CursorApplicationContext(exitEvent, exitComplete, settingsEvent, preferences, showSettings))
                    Application.Run(context);
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                bool hadAppliedTheme = activationAttempted && startupPreferences != null && startupPreferences.Enabled;
                Exception recoveryError = null;
                if (hadAppliedTheme)
                {
                    try
                    {
                        CursorScheme.RestoreBackup();
                        startupPreferences.Enabled = false;
                        startupPreferences.Save();
                    }
                    catch (Exception failedRecovery) { recoveryError = failedRecovery; }
                }
                string message = hadAppliedTheme
                    ? recoveryError == null
                        ? "启动失败，已恢复系统鼠标并关闭自动应用。\n\n" + error.Message
                        : "启动失败，无法确认系统鼠标及保存状态已恢复。请检查 Windows 鼠标设置。\n\n" + error.Message + "\n\n恢复错误：" + recoveryError.Message
                    : "程序启动失败。系统鼠标未更改。\n\n" + error.Message;
                MessageBox.Show(message, "Pointerworks", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        GC.KeepAlive(instanceMutex);
    }

    internal static void StopLegacyInstance()
    {
        Process[] legacy = Process.GetProcessesByName("CodexCursor");
        if (legacy.Length == 0) return;

        try
        {
            using (var exitEvent = EventWaitHandle.OpenExisting(LegacyExitEventName))
            {
                exitEvent.Set();
                foreach (Process process in legacy)
                    if (!process.HasExited && !process.WaitForExit(5000))
                        throw new InvalidOperationException("旧版鼠标程序没有退出。为避免多个程序争用系统指针，Pointerworks 未启动。");
            }
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            throw new InvalidOperationException("检测到 CodexCursor.exe 正在运行。请先关闭旧版鼠标程序，再启动 Pointerworks。");
        }
        finally
        {
            foreach (Process process in legacy) process.Dispose();
        }
    }

    private static void RenderSettingsPreview(string path)
    {
        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        using (var form = new SettingsForm(new CursorPreferences(), delegate { }))
        {
            form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-32000, -32000);
            form.Show(); Application.DoEvents();
            using (var bitmap = new Bitmap(form.Width, form.Height))
            {
                form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
                bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
        }
    }

    private static void StopAndUninstall()
    {
        WithRuntimeStopped(MutexName, ExitEventName, 10000, CursorScheme.UninstallAndRestore);
    }

    internal static void WithRuntimeStopped(string mutexName, string exitEventName, int timeoutMs, Action uninstall)
    {
        // The desktop and installed entry points have different executable names.
        // Their shared mutex proves that runtime restoration has finished and
        // prevents another instance from starting while uninstall writes state.
        bool acquired = false;
        using (var mutex = new Mutex(false, mutexName))
        {
            try
            {
                try { acquired = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; } // ownership transfers to this caller.
                if (!acquired)
                {
                    using (var exitEvent = EventWaitHandle.OpenExisting(exitEventName)) exitEvent.Set();
                    try { acquired = mutex.WaitOne(timeoutMs); }
                    catch (AbandonedMutexException) { acquired = true; } // ownership transfers to this caller.
                    if (!acquired) throw new InvalidOperationException("运行中的 Pointerworks 未能在超时内退出。");
                }
                uninstall();
            }
            finally { if (acquired) mutex.ReleaseMutex(); }
        }
    }
}

internal sealed class CursorApplicationContext : ApplicationContext, IDisposable
{
    private readonly NotifyIcon tray;
    private readonly Icon trayIcon;
    private readonly ContextMenuStrip menu;
    private readonly HotkeyWindow hotkey;
    private readonly RegisteredWaitHandle exitWait, settingsWait;
    private readonly EventWaitHandle exitComplete;
    private CursorPreferences preferences;
    private SettingsForm settingsForm;
    private DesktopClickAnimator clickAnimator;
    private bool desktopFeedbackStopped;
    private bool exiting;

    public CursorApplicationContext(EventWaitHandle exitEvent, EventWaitHandle exitComplete, EventWaitHandle settingsEvent, CursorPreferences preferences, bool showSettings, bool enableDesktopFeedback = true)
    {
        this.exitComplete = exitComplete;
        this.preferences = preferences;
        try
        {
            menu = new ContextMenuStrip();
            menu.Items.Add("打开设置…", null, delegate { OpenSettings(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出并保留静态配色", null, delegate { ExitAndKeepTheme(); });
            menu.Items.Add("退出并恢复系统", null, delegate { ExitAndRestore(); });
            trayIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            tray = new NotifyIcon { Icon = trayIcon ?? SystemIcons.Application, Text = "Pointerworks · 系统指针工作台", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { OpenSettings(); };
            hotkey = new HotkeyWindow(ExitAndRestore);
            exitWait = ThreadPool.RegisterWaitForSingleObject(exitEvent, delegate { hotkey.BeginInvoke(ExitAndRestore); }, null, Timeout.Infinite, true);
            settingsWait = ThreadPool.RegisterWaitForSingleObject(settingsEvent, delegate { hotkey.BeginInvoke(OpenSettings); }, null, Timeout.Infinite, true);
            if (enableDesktopFeedback && preferences.Enabled && CursorScheme.IsActive()) StartClickAnimation(preferences);
            if (showSettings) OpenSettings();
        }
        catch
        {
            StopClickAnimation();
            if (exitWait != null) exitWait.Unregister(null);
            if (settingsWait != null) settingsWait.Unregister(null);
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            if (trayIcon != null) trayIcon.Dispose();
            if (menu != null) menu.Dispose();
            if (hotkey != null) hotkey.Dispose();
            if (settingsForm != null) settingsForm.Dispose();
            throw;
        }
    }

    private void OpenSettings()
    {
        if (exiting) return;
        if (settingsForm == null || settingsForm.IsDisposed)
        {
            var form = new SettingsForm(preferences, delegate(CursorPreferences next)
            {
                CursorPreferences previous = preferences.Clone();
                if (next.Enabled) Program.StopLegacyInstance();
                try
                {
                    StopClickAnimation();
                    CursorScheme.ApplyPreferences(next);
                    if (next.Enabled) StartClickAnimation(next);
                    else SetDesktopFeedbackStopped(false);
                    preferences = next.Clone();
                }
                catch (Exception applyError)
                {
                    try
                    {
                        StopClickAnimation();
                        CursorScheme.ApplyPreferences(previous);
                        if (previous.Enabled) StartClickAnimation(previous);
                        else SetDesktopFeedbackStopped(false);
                    }
                    catch (Exception rollbackError)
                    {
                        throw new InvalidOperationException("应用未完成，恢复上一方案时也遇到问题。", new AggregateException(applyError, rollbackError));
                    }
                    throw;
                }
            }, delegate(bool enabled)
            {
                CursorPreferences.SetStartup(enabled);
                preferences.Startup = enabled;
            });
            form.FormClosed += delegate
            {
                if (Object.ReferenceEquals(settingsForm, form)) settingsForm = null;
                if (!exiting && clickAnimator == null && !desktopFeedbackStopped) ExitApplication(false);
            };
            settingsForm = form;
            form.SetDesktopFeedbackStopped(desktopFeedbackStopped);
        }
        if (!settingsForm.Visible) settingsForm.Show();
        if (settingsForm.WindowState == FormWindowState.Minimized) settingsForm.WindowState = FormWindowState.Normal;
        settingsForm.Activate();
    }

    private void ExitAndRestore()
    {
        ExitApplication(true);
    }

    private void StartClickAnimation(CursorPreferences next)
    {
        clickAnimator = new DesktopClickAnimator(next, CursorScheme.ReadVectorDocument(next.VectorFingerprint),
            DesktopClickAnimator.CurrentCursorSize(), delegate(Exception error)
            {
                StopClickAnimation();
                SetDesktopFeedbackStopped(true);
                tray.BalloonTipTitle = "点击反馈已停止";
                tray.BalloonTipText = "静态配色保留。重新应用可重试。";
                tray.ShowBalloonTip(4000);
                Debug.WriteLine(error);
            });
        SetDesktopFeedbackStopped(false);
    }

    private void SetDesktopFeedbackStopped(bool stopped)
    {
        desktopFeedbackStopped = stopped;
        if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.SetDesktopFeedbackStopped(stopped);
    }

    private void StopClickAnimation()
    {
        DesktopClickAnimator previous = clickAnimator;
        clickAnimator = null;
        if (previous != null) previous.Dispose();
    }

    private void ExitAndKeepTheme()
    {
        ExitApplication(false);
    }

    private void ExitApplication(bool restoreTheme)
    {
        if (exiting) return;
        if (settingsForm != null && settingsForm.IsApplying)
        {
            tray.BalloonTipTitle = "正在应用配色"; tray.BalloonTipText = "完成后可再次退出。"; tray.ShowBalloonTip(3000);
            return;
        }
        StopClickAnimation();
        if (restoreTheme && preferences.Enabled)
        {
            CursorPreferences disabled = preferences.Clone();
            disabled.Enabled = false;
            try
            {
                CursorScheme.ApplyPreferences(disabled);
                preferences = disabled;
            }
            catch (Exception error)
            {
                MessageBox.Show("恢复原鼠标方案失败，程序仍保持运行。\n\n" + error.Message, "退出没有完成", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }
        exiting = true;
        if (settingsForm != null) { settingsForm.Dispose(); settingsForm = null; }
        tray.Visible = false; tray.Dispose();
        if (trayIcon != null) trayIcon.Dispose();
        menu.Dispose();
        hotkey.Dispose(); exitWait.Unregister(null); settingsWait.Unregister(null);
        if (restoreTheme) exitComplete.Set();
        ExitThread();
    }

    protected override void ExitThreadCore() { if (!exiting) ExitAndKeepTheme(); if (exiting) base.ExitThreadCore(); }
    public new void Dispose() { if (!exiting) ExitAndKeepTheme(); base.Dispose(); }
}

internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WmHotkey = 0x0312, WmAppInvoke = 0x8002, HotkeyId = 0xC0DE;
    private readonly Action callback;
    private readonly ConcurrentQueue<Action> pending = new ConcurrentQueue<Action>();
    private readonly object sync = new object();
    private bool disposed;
    public HotkeyWindow(Action callback)
    {
        this.callback = callback;
        CreateHandle(new CreateParams { Caption = "CodexCursorHotkey", Parent = new IntPtr(-3) });
        Native.RegisterHotKey(Handle, HotkeyId, Native.ModControl | Native.ModAlt, Native.VkEscape);
    }
    public void BeginInvoke(Action action)
    {
        lock (sync)
        {
            if (disposed || Handle == IntPtr.Zero) return;
            pending.Enqueue(action);
            if (!Native.PostMessage(Handle, WmAppInvoke, IntPtr.Zero, IntPtr.Zero)) ClearPending();
        }
    }
    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmHotkey && message.WParam.ToInt32() == HotkeyId) { callback(); return; }
        if (message.Msg == WmAppInvoke)
        {
            Action action;
            while (true)
            {
                lock (sync)
                {
                    if (disposed || !pending.TryDequeue(out action)) return;
                }
                action();
            }
        }
        base.WndProc(ref message);
    }
    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            ClearPending();
            if (Handle != IntPtr.Zero)
            {
                Native.UnregisterHotKey(Handle, HotkeyId);
                DestroyHandle();
            }
        }
    }

    private void ClearPending()
    {
        Action ignored;
        while (pending.TryDequeue(out ignored)) { }
    }
}

internal static class CursorScheme
{
    private const string BackupKeyPath = @"Software\CodexCursorMelodyPink", CursorKeyPath = @"Control Panel\Cursors";
    private const string SchemeKeyPath = @"Control Panel\Cursors\Schemes";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run", StartupValueName = "CodexCursorMelodyPink";
    private const string InstalledValueName = "BackupCreated", SchemeName = "自定义指针", LegacySchemeName = "少女粉 深莓粉边（无光晕）";
    private const string SchemeNameBackupValue = "Scheme_CustomName";
    internal static string ProfileStoreRootOverride { get; set; }
    private static readonly CursorRoleDefinition[] Roles = CursorRoleCatalog.All;
    private static string BaseDirectory { get { return AppDomain.CurrentDomain.BaseDirectory; } }
    private static string CursorDirectory { get { return Path.Combine(BaseDirectory, "cursors"); } }

    internal static VectorCursorDocument ReadVectorDocument(string fingerprint)
    {
        return ReadVectorDocument(fingerprint, BaseDirectory);
    }

    internal static VectorCursorDocument ReadVectorDocument(string fingerprint, string resourceRoot)
    {
        string source = Path.Combine(Path.GetFullPath(resourceRoot), "source");
        string snapshot = VectorCursorDocument.VersionedUserPath(fingerprint);
        VectorCursorDocument document = new VectorCursorDocument(Path.Combine(source, "cursor-vectors.json"),
            Path.Combine(source, "cursor-render-styles.json"), snapshot);
        if (String.Equals(fingerprint, VectorCursorDocument.PreviousDefaultFingerprint, StringComparison.OrdinalIgnoreCase)
            && !String.Equals(document.SourceFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            string revisionRoot = Path.Combine(Path.GetFullPath(resourceRoot), "revisions", VectorCursorDocument.PreviousDefaultFingerprint);
            string digest;
            try { digest = CursorAssetBuilder.SourceFingerprint(revisionRoot); }
            catch (IOException error)
            {
                throw new InvalidDataException("旧版鼠标资源缺失或损坏，未更改系统鼠标。请重新解压完整文件夹。", error);
            }
            if (digest != VectorCursorDocument.PreviousResourceFingerprint)
                throw new InvalidDataException("旧版鼠标资源缺失或损坏，未更改系统鼠标。请重新解压完整文件夹。");
            source = Path.Combine(revisionRoot, "source");
            document = new VectorCursorDocument(Path.Combine(source, "cursor-vectors.json"),
                Path.Combine(source, "cursor-render-styles.json"), snapshot);
        }
        string expectedFingerprint = String.IsNullOrEmpty(fingerprint) ? document.SourceFingerprint : fingerprint;
        if (!String.Equals(document.Fingerprint, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("已应用的矢量指针快照缺失或损坏，未更改系统鼠标。");
        CursorAssetBuilder.OriginalBindingsFingerprint(document.Renderer, document.SourceFingerprint);
        return document;
    }

    internal static bool IsActive()
    {
        using (RegistryKey cursors = Registry.CurrentUser.OpenSubKey(CursorKeyPath))
        {
            if (cursors == null || !String.Equals(Convert.ToString(cursors.GetValue("", null)), SchemeName, StringComparison.Ordinal)) return false;
            string profiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexCursorMelodyPink", "profiles") + Path.DirectorySeparatorChar;
            string original = Path.Combine(BaseDirectory, "cursors") + Path.DirectorySeparatorChar;
            foreach (CursorRoleDefinition role in Roles)
            {
                string path = Convert.ToString(cursors.GetValue(role.Name, null));
                if (String.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                string full = Path.GetFullPath(path);
                if (!full.StartsWith(profiles, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(original, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
    }

    internal static string GetAppliedCursorPath(string role)
    {
        using (RegistryKey cursors = Registry.CurrentUser.OpenSubKey(CursorKeyPath))
        {
            if (cursors == null || !String.Equals(Convert.ToString(cursors.GetValue("", null)), SchemeName, StringComparison.Ordinal)) return null;
            string path = Convert.ToString(cursors.GetValue(role, null));
            return File.Exists(path) ? path : null;
        }
    }

    private static string BuildProfile(CursorPreferences preferences)
    {
        return BuildProfile(preferences, BaseDirectory);
    }

    internal static string BuildProfile(CursorPreferences preferences, string resourceRoot)
    {
        VectorCursorDocument document = ReadVectorDocument(preferences.VectorFingerprint, resourceRoot);
        return CursorAssetBuilder.BuildProfile(document.SourceAssetRoot, preferences.Fill, preferences.Edge,
            preferences.Geometry, ProfileStoreRootOverride, document.Renderer, document.Fingerprint);
    }

    public static void InstallAndActivate(CursorPreferences preferences)
    {
        ApplyPreferences(preferences);
    }

    public static bool ValidateAssets(out string missingPath)
    {
        foreach (CursorRoleDefinition role in Roles)
        {
            string path = Path.Combine(CursorDirectory, role.File);
            if (!File.Exists(path)) { missingPath = path; return false; }
        }
        missingPath = null;
        return true;
    }

    public static void ApplyPreferences(CursorPreferences next)
    {
        string nextRoot = next.Enabled ? BuildProfile(next) : BaseDirectory;
        string missing;
        if (next.Enabled && !ValidateProfile(nextRoot, out missing)) throw new InvalidDataException("生成的鼠标方案缺少资源：" + missing);
        CursorPreferences previous = CursorPreferences.Load();
        string snapshotPath = BackupKeyPath + ".apply-" + Guid.NewGuid().ToString("N");
        bool captured = false;
        try
        {
            BackupOnce();
            CaptureCurrentState(snapshotPath); captured = true;
            if (next.Enabled)
            {
                ActivateCustomScheme(nextRoot);
            }
            else
            {
                RestoreBackup();
            }
            CursorPreferences.SetStartup(next.Startup);
            next.Save();
        }
        catch (Exception error)
        {
            Exception rollbackError = null;
            if (captured) try { RestoreSnapshot(snapshotPath); } catch (Exception rollback) { rollbackError = rollback; }
            try { CursorPreferences.SetStartup(previous.Startup); } catch (Exception rollback) { if (rollbackError == null) rollbackError = rollback; }
            if (rollbackError != null) throw new InvalidOperationException("设置失败，且系统回滚也遇到问题。请从设置中恢复原鼠标。", new AggregateException(error, rollbackError));
            throw;
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(snapshotPath, false); } catch { }
        }
    }

    private static void BackupOnce()
    {
        using (var existing = Registry.CurrentUser.OpenSubKey(BackupKeyPath, true))
        {
            if (existing != null && Convert.ToInt32(existing.GetValue(InstalledValueName, 0)) == 1)
            {
                if (existing.GetValue("Has_" + SchemeNameBackupValue, null) == null)
                    using (RegistryKey schemes = Registry.CurrentUser.OpenSubKey(SchemeKeyPath))
                        CaptureValue(existing, schemes, SchemeNameBackupValue, SchemeName);
                return;
            }
        }
        Registry.CurrentUser.DeleteSubKeyTree(BackupKeyPath, false);
        try
        {
            using (var backup = Registry.CurrentUser.CreateSubKey(BackupKeyPath))
            {
                using (RegistryKey cursors = Registry.CurrentUser.OpenSubKey(CursorKeyPath))
                {
                    foreach (CursorRoleDefinition role in Roles) CaptureValue(backup, cursors, "Cursor_" + role.Name, role.Name);
                    CaptureValue(backup, cursors, "Cursor_Default", "");
                    CaptureValue(backup, cursors, "Cursor_SchemeSource", "Scheme Source");
                    CaptureValue(backup, cursors, "Touch_ContactVisualization", "ContactVisualization");
                    CaptureValue(backup, cursors, "Touch_GestureVisualization", "GestureVisualization");
                }
                using (RegistryKey schemes = Registry.CurrentUser.OpenSubKey(SchemeKeyPath))
                {
                    CaptureValue(backup, schemes, "Scheme_Custom", LegacySchemeName);
                    CaptureValue(backup, schemes, SchemeNameBackupValue, SchemeName);
                }
                using (RegistryKey run = Registry.CurrentUser.OpenSubKey(RunKeyPath)) CaptureValue(backup, run, "Run_Startup", StartupValueName);
                if (Convert.ToInt32(backup.GetValue("Has_Cursor_Arrow", 0)) != 1 || backup.GetValue("Kind_Cursor_Arrow") == null)
                    throw new InvalidDataException("鼠标原始设置没有完整备份，未更改系统光标。");
                backup.SetValue(InstalledValueName, 1, RegistryValueKind.DWord);
            }
        }
        catch { Registry.CurrentUser.DeleteSubKeyTree(BackupKeyPath, false); throw; }
    }

    private static void CaptureValue(RegistryKey snapshot, RegistryKey source, string snapshotName, string sourceName)
    {
        object value = source == null ? null : source.GetValue(sourceName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        snapshot.SetValue("Has_" + snapshotName, value == null ? 0 : 1, RegistryValueKind.DWord);
        if (value != null)
        {
            RegistryValueKind kind = source.GetValueKind(sourceName);
            snapshot.SetValue(snapshotName, value, kind);
            snapshot.SetValue("Kind_" + snapshotName, (int)kind, RegistryValueKind.DWord);
        }
    }

    private static void CaptureCurrentState(string snapshotPath)
    {
        using (RegistryKey snapshot = Registry.CurrentUser.CreateSubKey(snapshotPath))
        {
            using (RegistryKey cursors = Registry.CurrentUser.OpenSubKey(CursorKeyPath))
            {
                foreach (CursorRoleDefinition role in Roles) CaptureValue(snapshot, cursors, "Cursor_" + role.Name, role.Name);
                CaptureValue(snapshot, cursors, "Cursor_Default", "");
                CaptureValue(snapshot, cursors, "Cursor_SchemeSource", "Scheme Source");
                CaptureValue(snapshot, cursors, "Touch_ContactVisualization", "ContactVisualization");
                CaptureValue(snapshot, cursors, "Touch_GestureVisualization", "GestureVisualization");
            }
            using (RegistryKey schemes = Registry.CurrentUser.OpenSubKey(SchemeKeyPath))
            {
                CaptureValue(snapshot, schemes, "Scheme_Custom", LegacySchemeName);
                CaptureValue(snapshot, schemes, SchemeNameBackupValue, SchemeName);
            }
        }
    }

    private static void RestoreSnapshot(string snapshotPath)
    {
        using (RegistryKey snapshot = Registry.CurrentUser.OpenSubKey(snapshotPath))
        {
            if (snapshot == null) throw new InvalidOperationException("找不到应用前的系统设置快照。");
            using (RegistryKey cursors = Registry.CurrentUser.CreateSubKey(CursorKeyPath))
            {
                foreach (CursorRoleDefinition role in Roles) RestoreValue(snapshot, cursors, "Cursor_" + role.Name, role.Name);
                RestoreValue(snapshot, cursors, "Cursor_Default", "");
                RestoreValue(snapshot, cursors, "Cursor_SchemeSource", "Scheme Source");
                RestoreValue(snapshot, cursors, "Touch_ContactVisualization", "ContactVisualization");
                RestoreValue(snapshot, cursors, "Touch_GestureVisualization", "GestureVisualization");
            }
            using (RegistryKey schemes = Registry.CurrentUser.CreateSubKey(SchemeKeyPath)) RestoreSchemeValues(snapshot, schemes);
        }
        Native.ReloadSystemCursors();
    }

    private static void ActivateCustomScheme(string profileRoot)
    {
        string cursorDirectory = Path.Combine(profileRoot, "cursors");
        string[] paths = new string[Roles.Length];
        using (RegistryKey cursors = Registry.CurrentUser.CreateSubKey(CursorKeyPath))
        {
            cursors.SetValue("", SchemeName, RegistryValueKind.String); cursors.SetValue("Scheme Source", 0, RegistryValueKind.DWord);
            for (int i = 0; i < Roles.Length; i++) { paths[i] = Path.Combine(cursorDirectory, Roles[i].File); cursors.SetValue(Roles[i].Name, paths[i], RegistryValueKind.String); }
            cursors.SetValue("ContactVisualization", 0, RegistryValueKind.DWord);
            cursors.SetValue("GestureVisualization", 0, RegistryValueKind.DWord);
        }
        using (RegistryKey schemes = Registry.CurrentUser.CreateSubKey(SchemeKeyPath)) schemes.SetValue(SchemeName, string.Join(",", paths), RegistryValueKind.String);
        Native.ReloadSystemCursors();
    }

    public static void RestoreBackup()
    {
        using (var backup = Registry.CurrentUser.OpenSubKey(BackupKeyPath))
        {
            if (backup == null || Convert.ToInt32(backup.GetValue(InstalledValueName, 0)) != 1) { Native.ReloadSystemCursors(); return; }
            using (var cursors = Registry.CurrentUser.CreateSubKey(CursorKeyPath))
            {
                foreach (CursorRoleDefinition role in Roles) RestoreValue(backup, cursors, "Cursor_" + role.Name, role.Name);
                RestoreValue(backup, cursors, "Cursor_Default", ""); RestoreValue(backup, cursors, "Cursor_SchemeSource", "Scheme Source");
                RestoreValue(backup, cursors, "Touch_ContactVisualization", "ContactVisualization");
                RestoreValue(backup, cursors, "Touch_GestureVisualization", "GestureVisualization");
            }
            using (RegistryKey schemes = Registry.CurrentUser.CreateSubKey(SchemeKeyPath)) RestoreSchemeValues(backup, schemes);
        }
        Native.ReloadSystemCursors();
    }

    private static void RestoreValue(RegistryKey backup, RegistryKey target, string backupName, string targetName)
    {
        if (Convert.ToInt32(backup.GetValue("Has_" + backupName, 0)) == 1)
        {
            RegistryValueKind kind = (RegistryValueKind)Convert.ToInt32(backup.GetValue("Kind_" + backupName, (int)RegistryValueKind.String));
            target.SetValue(targetName, backup.GetValue(backupName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), kind);
        }
        else target.DeleteValue(targetName, false);
    }

    private static void RestoreSchemeValues(RegistryKey snapshot, RegistryKey schemes)
    {
        RestoreValue(snapshot, schemes, "Scheme_Custom", LegacySchemeName);
        if (snapshot.GetValue("Has_" + SchemeNameBackupValue, null) != null)
            RestoreValue(snapshot, schemes, SchemeNameBackupValue, SchemeName);
        else
            RemoveGeneratedScheme(schemes, SchemeName);
    }

    private static void RemoveGeneratedScheme(RegistryKey schemes, string name)
    {
        string value = Convert.ToString(schemes.GetValue(name, null));
        if (String.IsNullOrEmpty(value)) return;
        string[] paths = value.Split(',');
        if (paths.Length != Roles.Length) return;
        string profileRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexCursorMelodyPink", "profiles") + Path.DirectorySeparatorChar;
        string sourceRoot = Path.Combine(BaseDirectory, "cursors") + Path.DirectorySeparatorChar;
        foreach (string path in paths)
        {
            string fullPath;
            try { fullPath = Path.GetFullPath(path.Trim()); }
            catch { return; }
            if (!fullPath.StartsWith(profileRoot, StringComparison.OrdinalIgnoreCase)
                && !fullPath.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase)) return;
        }
        schemes.DeleteValue(name, false);
    }

    public static void UninstallAndRestore()
    {
        RestoreBackup();
        using (RegistryKey backup = Registry.CurrentUser.OpenSubKey(BackupKeyPath))
        using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            if (backup != null && Convert.ToInt32(backup.GetValue(InstalledValueName, 0)) == 1
                && backup.GetValue("Has_Run_Startup", null) != null)
                RestoreValue(backup, run, "Run_Startup", StartupValueName);
        // Startup can precede the first cursor application, so a valid backup
        // may contain this executable's own registration. Never leave that
        // command pointing at the file being uninstalled; retain foreign ones.
        using (Process process = Process.GetCurrentProcess())
            CursorPreferences.RemoveStartupIfOwned(process.MainModule.FileName);
        if (CursorPreferences.HasSavedPreferences)
        {
            CursorPreferences preferences = CursorPreferences.Load();
            preferences.Enabled = false;
            preferences.Startup = false;
            preferences.Save();
        }
        Registry.CurrentUser.DeleteSubKeyTree(BackupKeyPath, false);
    }

    private static bool ValidateProfile(string root, out string missingPath)
    {
        string originalRoot = BaseDirectory;
        if (string.Equals(root, originalRoot, StringComparison.OrdinalIgnoreCase)) return ValidateAssets(out missingPath);
        foreach (CursorRoleDefinition role in Roles)
        {
            string path = Path.Combine(root, "cursors", role.File);
            if (!File.Exists(path)) { missingPath = path; return false; }
        }
        missingPath = null; return true;
    }
}

internal static class Native
{
    public const uint ModAlt = 0x0001, ModControl = 0x0002, VkEscape = 0x1B;
    public const int WmAppExit = 0x8001;
    private const uint SpiSetCursors = 0x0057;
    public static void ReloadSystemCursors()
    {
        if (!SystemParametersInfo(SpiSetCursors, 0, IntPtr.Zero, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows 无法重新加载系统鼠标指针。");
    }
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SystemParametersInfo(uint action, uint parameter, IntPtr value, uint flags);
}
