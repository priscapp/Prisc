using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Prisc.UI.Helpers;

namespace Prisc.Util
{
    public class CommandLineEventArgs : EventArgs
    {
        /// <summary>What the batched launches asked for; never mixed — uploads and edits arrive
        /// as separate events.</summary>
        public CliCommandKind Command { get; }

        /// <summary>The paths, from every launch in the batch.</summary>
        public string[] Args { get; }

        public CommandLineEventArgs(CliCommandKind command, string[] args)
        {
            Command = command;
            Args = args;
        }
    }

    public record SendArgsRequestModel(int pid, string[] args);

    internal sealed class MutexArgsForwarder : IDisposable
    {
        public event EventHandler<CommandLineEventArgs> ArgsReceived;

        /// <summary>A second instance was launched with no arguments — the user clicked the app
        /// icon while Prisc was already running and expects a window, not silence.</summary>
        public event EventHandler ShowMainWindowRequested;

        private const int MaxMessageSize = 1024 * 1024;

        private bool _ready;
        private bool _showPending;
        // one batch per command: an "edit" launch must never be folded into an upload, or the
        // other way round, however close together they arrive
        private readonly List<string> _uploadBatch = new List<string>();
        private readonly List<string> _editBatch = new List<string>();
        private System.Timers.Timer _notifyTimer;
        private Mutex _mutex;
        private Thread _hostThread;
        private CancellationTokenSource _cts;

        public MutexArgsForwarder()
        {
            _ready = false;
            _notifyTimer = new System.Timers.Timer();
            _notifyTimer.Interval = 1000;
            _notifyTimer.Elapsed += OnCommandLineBatchTimerTick;
            _cts = new CancellationTokenSource();
        }

        /// <summary>
        /// If this method returns true, app should continue startup. If false, the args have been forwarded to another already running instance, and you should exit.
        /// </summary>
        public async Task<bool> Startup(string[] args)
        {
            Dispose();

            bool created;
            try
            {
                _mutex = CreateMutex(out created);
            }
            catch (Exception ex)
            {
                // stale or inaccessible named mutex — assume we are the first instance.
                Debug.WriteLine("MutexArgsForwarder: failed to acquire named mutex: " + ex.Message);
                SentryConfig.CaptureHandled(ex, "mutex.acquire");
                _mutex = null;
                created = true;
            }

            if (!created)
            {
                try
                {
                    // an empty launch is still sent: it tells the running instance to
                    // surface its main window (ShowMainWindowRequested on the other side) — unless
                    // nobody asked for this launch (login item / background update restart), which
                    // must never pop a window on the instance that is already running.
                    if (!Program.IsAutoStarted || (args != null && args.Length > 0))
                        await SendArgsToRemote(args ?? Array.Empty<string>());
                }
                catch (UnauthorizedAccessException ex)
                {
                    // The running instance's pipe refuses us. CLOWD-3G was an elevated instance,
                    // whose default pipe DACL lets everyone but administrators only read, reached
                    // by a launch that was not; the pipe now grants this user (CreatePipeServer),
                    // so this should be gone — reported under its own operation so a remaining
                    // case is seen. Nothing here can reach that instance, and starting a second
                    // copy beside it would double the tray icon and every hotkey, so say so rather
                    // than failing startup with a stack trace.
                    Debug.WriteLine("MutexArgsForwarder: the running instance refused the arguments: " + ex.Message);
                    SentryConfig.CaptureHandled(ex, "mutex.forward-denied");
                    await NiceDialog.ShowNoticeAsync(null, NiceDialogIcon.Warning,
                        "Prisc is already running, but this copy cannot reach it (it may be running with administrator rights). " +
                        "Exit Prisc from its tray icon and start it again.",
                        "Prisc is already running");
                }
                finally
                {
                    // Can't call dispose here, we don't own the mutex and Dispose will try to release the mutex
                    _mutex.Dispose();
                    _mutex = null;
                }

                return false;
            }
            else
            {
                _hostThread = new Thread(ListenForConnectionRequests);
                _hostThread.IsBackground = true;
                _hostThread.Priority = ThreadPriority.BelowNormal;
                _hostThread.Start();
                ProcessArgs(Process.GetCurrentProcess().Id, args, remote: false);
                return true;
            }
        }

        /// <summary>
        /// Call this method to start recieving queued command line arguments
        /// </summary>
        public void Ready()
        {
            _ready = true;
            OnCommandLineBatchTimerTick(this, new EventArgs());

            if (_showPending)
            {
                _showPending = false;
                ShowMainWindowRequested?.Invoke(this, EventArgs.Empty);
            }
        }

        private void RequestShowMainWindow()
        {
            // no batching timer here — showing a window a second late feels broken.
            if (_ready)
                ShowMainWindowRequested?.Invoke(this, EventArgs.Empty);
            else
                _showPending = true;
        }

        private Task SendArgsToRemote(string[] args) => SendArgsToRunningInstanceAsync(args);

        /// <summary>Hands <paramref name="args"/> to the Prisc instance that owns the
        /// single-instance mutex, over its pipe. Throws <see cref="TimeoutException"/> when that
        /// instance does not take them within 5 s. Also used before startup by
        /// <see cref="PackagedLaunch"/>, which has no forwarder of its own.</summary>
        internal static async Task SendArgsToRunningInstanceAsync(string[] args)
        {
            var req = new SendArgsRequestModel(Process.GetCurrentProcess().Id, args);
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(req, PriscUiJsonContext.Default.SendArgsRequestModel));
            var prefix = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);

            // Pass our foreground rights on to the instance that will handle these args: we
            // were just launched (from the shell extension or a shortcut) so we hold them,
            // and it needs them to raise its window. Best-effort — it only works while we
            // are still the foreground interaction.
            try { Prisc.Interop.Foreground.AllowAny(); }
            catch (Exception ex) { Debug.WriteLine("MutexArgsForwarder: foreground grant failed: " + ex.Message); }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var pipeClient = new NamedPipeClientStream(".", Constants.PriscNamedPipe, PipeDirection.Out, PipeOptions.Asynchronous);
                await pipeClient.ConnectAsync(timeout.Token);
                await pipeClient.WriteAsync(prefix, 0, prefix.Length, timeout.Token);
                await pipeClient.WriteAsync(payload, 0, payload.Length, timeout.Token);
                await pipeClient.FlushAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("Unable to forward command line arguments to running Prisc instance.");
            }
        }

        private async void ListenForConnectionRequests()
        {
            var token = _cts;

            async Task AcceptConnection()
            {
                using var server = CreatePipeServer();

                await server.WaitForConnectionAsync(token.Token);

                var prefix = new byte[4];
                await ReadExactAsync(server, prefix, token.Token);
                var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
                if (length <= 0 || length > MaxMessageSize)
                    return;

                var payload = new byte[length];
                await ReadExactAsync(server, payload, token.Token);

                var req = JsonSerializer.Deserialize(Encoding.UTF8.GetString(payload), PriscUiJsonContext.Default.SendArgsRequestModel);
                if (req != null)
                    ProcessArgs(req.pid, req.args, remote: true);
            }

            int err = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await AcceptConnection();
                    err = 0;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("MutexArgsForwarder: unable to receive named pipe connection request: " + ex);
                    SentryConfig.CaptureHandled(ex, "mutex.pipe-accept");

                    // the pipe name itself is unusable on this platform (e.g. too long for a unix
                    // domain socket path) — retrying just reports the same defect five times over.
                    if (ex is ArgumentException)
                        return;

                    // a crashed previous instance can leave a stale unix domain socket behind which
                    // prevents the server pipe from binding — try removing it once and retrying.
                    if (err == 0)
                        TryDeleteStalePipe();

                    if (err++ > 3) return; // exit if several errors in a row.

                    try { await Task.Delay(500, token.Token); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }

        /// <summary>The single-instance mutex. On Windows its DACL grants the current user, so a
        /// launch at the other elevation level (the same user, elevated or not) can open what the
        /// first one created: the default DACL of an elevated process's object grants only
        /// administrators and SYSTEM, and the failed open used to read as "no other instance".
        /// Full control because opening an existing mutex through <see cref="MutexAcl"/> asks for
        /// it.</summary>
        private static Mutex CreateMutex(out bool created)
        {
            if (!OperatingSystem.IsWindows())
                return new Mutex(false, Constants.PriscMutex, out created);

            var security = new MutexSecurity();
            security.AddAccessRule(new MutexAccessRule(CurrentUserSid(), MutexRights.FullControl, AccessControlType.Allow));
            return MutexAcl.Create(false, Constants.PriscMutex, out created, security);
        }

        /// <summary>One listening instance of the single-instance pipe. On Windows its DACL grants
        /// the current user read/write — what a client connecting to send needs — so a launch that
        /// is not elevated can reach an instance that is (CLOWD-3G): the default DACL of an elevated
        /// process's pipe lets everyone but administrators only read. Also new instances, which
        /// the listen loop creates while a slow client may still hold the previous one open.</summary>
        private static NamedPipeServerStream CreatePipeServer()
        {
            if (!OperatingSystem.IsWindows())
            {
                return new NamedPipeServerStream(
                    Constants.PriscNamedPipe, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            }

            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(CurrentUserSid(),
                PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
            return NamedPipeServerStreamAcl.Create(
                Constants.PriscNamedPipe, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, inBufferSize: 0, outBufferSize: 0, security);
        }

        [SupportedOSPlatform("windows")]
        private static SecurityIdentifier CurrentUserSid()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User ?? throw new InvalidOperationException("The current user has no SID.");
        }

        private static void TryDeleteStalePipe()
        {
            if (OperatingSystem.IsWindows())
                return;

            try
            {
                var stale = Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + Constants.PriscNamedPipe);
                if (File.Exists(stale))
                    File.Delete(stale);
            }
            catch
            {
                // best effort
            }
        }

        private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int r = await stream.ReadAsync(buffer, read, buffer.Length - read, cancellationToken);
                if (r <= 0)
                    throw new EndOfStreamException("Pipe closed before the full message was received.");
                read += r;
            }
        }

        private void OnCommandLineBatchTimerTick(object sender, EventArgs e)
        {
            // we can turn this off now and process any collected files. timer will be started again if we recieve additional cli args
            _notifyTimer.Enabled = false;

            Flush(CliCommandKind.Upload, _uploadBatch);
            Flush(CliCommandKind.Edit, _editBatch);
        }

        private void Flush(CliCommandKind command, List<string> batch)
        {
            string[] args;
            lock (batch)
            {
                if (batch.Count == 0)
                    return;
                args = batch.ToArray();
                batch.Clear();
            }

            ArgsReceived?.Invoke(this, new CommandLineEventArgs(command, args));
        }

        private void ProcessArgs(int pid, string[] args, bool remote)
        {
            if (args == null || args.Length < 1)
            {
                // only meaningful from a second instance — our own argless startup already
                // decides window visibility (launch origin / first-run) in App.Startup.
                if (remote)
                    RequestShowMainWindow();
                return;
            }

            // each launch's command word is stripped here, per message — chunked launches
            // (the shell extension splits huge selections) merge into one flat path batch per
            // command, which is what lets "edit" count the whole selection before it opens anything
            var command = CliArgs.Parse(args);
            var batch = command.Kind switch
            {
                CliCommandKind.Upload => _uploadBatch,
                CliCommandKind.Edit => _editBatch,
                _ => null,
            };

            if (batch == null)
            {
                // a bare command word: nothing to do, but a second launch still meant "show me Prisc"
                if (remote)
                    RequestShowMainWindow();
                return;
            }

            // restarted below: the batch closes a second after the last launch of a burst
            _notifyTimer.Enabled = false;

            lock (batch)
                batch.AddRange(command.Paths);

            if (_ready)
                _notifyTimer.Enabled = true;
        }

        public void Dispose()
        {
            _notifyTimer.Enabled = false;
            _ready = false;
            _cts.Cancel();
            _cts = new CancellationTokenSource();

            if (_mutex != null)
            {
                // Never owned: the mutex is constructed with initiallyOwned:false purely to detect a
                // second instance, so there is nothing to release (ReleaseMutex always threw
                // here). Disposing closes our handle, which frees the name for
                // the next instance.
                try { _mutex.Dispose(); }
                catch { }

                _mutex = null;
            }
        }
    }
}
