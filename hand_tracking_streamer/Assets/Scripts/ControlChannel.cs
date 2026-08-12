// ControlChannel.cs — let the PC drive the headset (docs/quest-app-protocol.md §3).
//
// Drop into hand_tracking_streamer/Assets/Scripts/ and attach to the same
// GameObject as AppManager. No inspector wiring required.
//
// ---------------------------------------------------------------------------
// What this is for
// ---------------------------------------------------------------------------
// Everything about a session currently requires someone to put the headset on
// and poke a menu in VR: pick a protocol, tick Head pose, tick Camera, press
// Start. That is fine once and miserable when the recorder is driving a
// protocol with many takes — and it is impossible to script, which means the
// data-collection app on the PC cannot own the session the way PROJECT_SPEC
// §3.1 says the daemon owns everything.
//
// The headset is already the TCP *client* on the telemetry socket, so that
// connection is open in both directions and the PC can simply write to it. No
// second port, no pairing, no discovery, and it works identically over Wi-Fi
// and over the cable.
//
// What this does NOT do is launch the app — there is no socket until the app is
// running. That is `adb shell am start`; see docs/quest-app-build.md §6.
//
// ---------------------------------------------------------------------------
// Why a separate connection of its own
// ---------------------------------------------------------------------------
// The PC has no way to tell its several inbound sockets apart (HandLandmark-
// Streamer makes one per hand, HeadPoseStreamer makes another), so it
// broadcasts commands to all of them. Only this component reads. The others
// must therefore discard whatever arrives, or their receive buffers fill and
// TCP flow control eventually blocks the PC's writes — see DrainInbound(),
// which the streamers call.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

public class ControlChannel : MonoBehaviour
{
    [Header("Logging")]
    [SerializeField] private bool m_logToHUD = true;
    [SerializeField] private string m_hudLogSource = "Left";

    /// <summary>Prefix of every command from the PC and every reply to it.</summary>
    public const string CommandPrefix = "!cmd ";
    public const string AckPrefix = "!ack ";

    private static readonly double TicksToNs = 1_000_000_000.0 / Stopwatch.Frequency;

    private TcpClient _tcp;
    private NetworkStream _stream;
    private Thread _reader;
    private volatile bool _running;

    // Commands arrive on the reader thread; almost everything they touch is
    // Unity API and must run on the main thread. So: queue, then drain in
    // Update(). Calling AppManager from the socket thread would be a crash
    // waiting for a slow day.
    private readonly ConcurrentQueue<string> _inbox = new ConcurrentQueue<string>();

    public int CommandsHandled { get; private set; }
    public string LastCommand { get; private set; } = "";

    private void Update()
    {
        var wanted = AppManager.Instance != null && AppManager.Instance.isStreaming;
        if (wanted && !_running) Connect();
        if (!wanted && _running) Disconnect();

        while (_inbox.TryDequeue(out var line)) Dispatch(line);
    }

    private void OnDestroy() => Disconnect();

    // -----------------------------------------------------------------------
    // transport
    // -----------------------------------------------------------------------
    private void Connect()
    {
        if (AppManager.Instance == null) return;
        // UDP has no return path to speak of; the control channel is TCP-only.
        if (AppManager.Instance.SelectedProtocol == 0) return;

        try
        {
            _tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            _tcp.Connect(AppManager.Instance.ServerIP, AppManager.Instance.ServerPort);
            _stream = _tcp.GetStream();
        }
        catch (Exception ex)
        {
            Log($"control channel unavailable: {ex.Message}");
            Close();
            return;
        }

        _running = true;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "hts-control" };
        _reader.Start();
        Log("control channel open");
    }

    private void ReadLoop()
    {
        var buffer = new byte[1024];
        var pending = new StringBuilder();
        try
        {
            while (_running)
            {
                var n = _stream.Read(buffer, 0, buffer.Length);
                if (n <= 0) break;                       // PC closed the socket
                pending.Append(Encoding.UTF8.GetString(buffer, 0, n));

                // Line framing: the PC terminates every command with '\n'.
                var text = pending.ToString();
                int nl;
                while ((nl = text.IndexOf('\n')) >= 0)
                {
                    _inbox.Enqueue(text.Substring(0, nl).Trim());
                    text = text.Substring(nl + 1);
                }
                pending.Clear();
                pending.Append(text);
            }
        }
        catch (Exception)
        {
            // A closed socket during shutdown is the normal path out of Read().
        }
        _running = false;
    }

    private void Disconnect()
    {
        _running = false;
        var reader = _reader;
        _reader = null;
        Close();
        if (reader != null && reader.IsAlive) reader.Join(500);
    }

    private void Close()
    {
        try { _stream?.Close(); } catch { }
        try { _tcp?.Close(); } catch { }
        _stream = null;
        _tcp = null;
    }

    private void Reply(string text)
    {
        try
        {
            var payload = Encoding.UTF8.GetBytes(AckPrefix + text + "\n");
            _stream?.Write(payload, 0, payload.Length);
        }
        catch { /* the PC will notice the missing ack */ }
    }

    // -----------------------------------------------------------------------
    // commands
    // -----------------------------------------------------------------------
    private void Dispatch(string line)
    {
        if (string.IsNullOrEmpty(line) || !line.StartsWith(CommandPrefix)) return;

        var body = line.Substring(CommandPrefix.Length).Trim();
        var parts = body.Split(' ');
        if (parts.Length == 0) return;

        var verb = parts[0].ToLowerInvariant();
        LastCommand = body;
        CommandsHandled++;

        switch (verb)
        {
            case "ping":
                Reply($"ping {(ulong)(Stopwatch.GetTimestamp() * TicksToNs)}");
                return;

            case "stop":
                AppManager.Instance?.StopStreaming();
                Reply("stop");
                return;

            case "video":
                HandleVideo(parts);
                return;

            case "headpose":
                AppManager.Instance?.SetHeadPose(IsOn(parts, 1));
                Reply($"headpose {(IsOn(parts, 1) ? "on" : "off")}");
                return;

            case "hand":
                if (parts.Length > 1) AppManager.Instance?.SetHandMode(parts[1]);
                Reply($"hand {(parts.Length > 1 ? parts[1] : "?")}");
                return;

            // `passthrough on` = see the room (MR-looking, for bring-up).
            // `passthrough off` = opaque VR, which is the study configuration.
            // Live rather than build-time because a rebuild is 15 minutes and
            // the right answer differs between bringing the rig up, running a
            // session, and eventually running VR against MR as a condition.
            case "passthrough":
                ImmersiveMode.Instance?.SetImmersive(!IsOn(parts, 1));
                Reply($"passthrough {(IsOn(parts, 1) ? "on" : "off")}");
                return;

            // Re-run the wrist alignment. It happens once per session by
            // design — re-aligning on every engage throws the scene to a new
            // place in the room whenever the operator clutches — so this is
            // how you redo it when the first one landed at an awkward moment.
            case "handalign":
                foreach (var applier in FindObjectsByType<SimStateApplier>(
                             FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                {
                    applier.RequestWristAlign();
                }
                Reply("handalign");
                return;

            default:
                // Unknown verbs are ignored rather than refused, so a newer
                // recorder talking to an older APK degrades to no-op.
                Reply($"unknown {verb}");
                return;
        }
    }

    private void HandleVideo(string[] parts)
    {
        if (parts.Length > 1 && (parts[1] == "on" || parts[1] == "off"))
        {
            AppManager.Instance?.SetPassthrough(parts[1] == "on");
            Reply($"video {parts[1]}");
            return;
        }

        int width = 0, height = 0, quality = 0, flip = -1, camera = -1;
        float fps = 0f;
        for (var i = 1; i < parts.Length; i++)
        {
            var kv = parts[i].Split('=');
            if (kv.Length != 2) continue;
            switch (kv[0].ToLowerInvariant())
            {
                case "res":
                    var wh = kv[1].Split('x');
                    if (wh.Length == 2)
                    {
                        int.TryParse(wh[0], out width);
                        int.TryParse(wh[1], out height);
                    }
                    break;
                case "fps": float.TryParse(kv[1], out fps); break;
                case "quality": int.TryParse(kv[1], out quality); break;
                // -1 means "not mentioned", so `!cmd video fps=5` does not
                // silently reset the row order the operator just corrected.
                case "flip": flip = kv[1] == "1" || kv[1] == "on" ? 1 : 0; break;
                case "camera":
                case "eye":
                    var side = kv[1].ToLowerInvariant();
                    if (side == "right" || side == "r") camera = 1;
                    else if (side == "left" || side == "l") camera = 0;
                    break;
            }
        }

        var streamer = FindFirstObjectByType<PassthroughStreamer>();
        if (streamer == null)
        {
            Reply("video no-streamer");
            return;
        }
        // Camera first: switching restarts the capture, so anything configured
        // before it would be applied to a camera that is about to be torn down.
        if (camera >= 0) streamer.SetCamera(camera == 1);
        if (flip >= 0) streamer.SetFlipVertical(flip == 1);
        streamer.Configure(width, height, fps, quality);
        Reply($"video camera={streamer.CameraName} res={width}x{height} "
              + $"fps={fps} quality={quality} flip={flip}");
    }

    private static bool IsOn(string[] parts, int index)
        => parts.Length > index && parts[index].ToLowerInvariant() == "on";

    private void Log(string message)
    {
        if (m_logToHUD && LogManager.Instance != null)
            LogManager.Instance.Log(m_hudLogSource, message);
        else
            UnityEngine.Debug.Log($"[ControlChannel] {message}");
    }

    // -----------------------------------------------------------------------
    // helper for the other streamers
    // -----------------------------------------------------------------------
    /// <summary>
    /// Discard anything the PC wrote to a socket nobody reads.
    /// </summary>
    /// <remarks>
    /// The PC broadcasts commands to every socket the headset opened, because
    /// it cannot tell which one belongs to the control channel. The streamers
    /// never read, so without this their receive buffers fill (64 KB or so) and
    /// TCP flow control blocks the PC's next write — which would look, from the
    /// PC, like the headset had stopped accepting commands. Non-blocking:
    /// DataAvailable is checked first, so this costs nothing when idle.
    /// </remarks>
    public static void DrainInbound(NetworkStream stream)
    {
        if (stream == null) return;
        try
        {
            var scratch = new byte[256];
            while (stream.DataAvailable) stream.Read(scratch, 0, scratch.Length);
        }
        catch { /* the socket is dying; the streamer's own error path handles it */ }
    }
}
