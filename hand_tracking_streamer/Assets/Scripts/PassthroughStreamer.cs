// PassthroughStreamer.cs — the video channel of the forked Hand Tracking Streamer.
//
// Drop into hand_tracking_streamer/Assets/Scripts/ and attach to one GameObject
// in the scene. Wire `m_cameraAccess` to a PassthroughCameraAccess component
// (MRUK v81+); everything else has a working default.
//
// Wire format: docs/quest-app-protocol.md §2. The 92-byte header written by
// BuildFrame() is mirrored byte for byte by
// quest/passthrough_stream.py::decode_header — there is no runtime negotiation,
// so the two change together or not at all.
//
// ---------------------------------------------------------------------------
// Written against the real MRUK 81 source, not the docs
// ---------------------------------------------------------------------------
// The first version of this file was written from Meta's published
// documentation without a compiler, and three of its assumptions were wrong.
// Reading Core/Scripts/PassthroughCameraAccess.cs in the resolved package
// corrected all three, and in every case the real API is *better*:
//
//   * the namespace is `Meta.XR`, not `Meta.XR.MRUtilityKit`;
//   * `Timestamp` is a `DateTime` on the **Unix epoch**, not a raw long. That
//     removes the need for a JNI call to android.os.SystemClock entirely —
//     DateTime.UtcNow is already on the same epoch, so the two clock reads
//     §2.3 needs are both plain managed calls;
//   * `GetTexture()` returns the component's internal `Texture2D` with
//     `Apply()` already called, so it can be handed straight to EncodeToJPG.
//     No GPU readback, no ReadPixels, no scratch texture — the entire
//     expensive path the first version worried about does not exist.
//
// One more thing the source gave away that the docs did not: `GetCameraPose()`
// resolves the head pose *at the capture timestamp*
// (`OVRPlugin.GetNodePoseStateAtTime`) and then applies `Intrinsics.LensOffset`.
// It is not "the pose now". That is exactly the semantics this protocol wants,
// so the pose in each frame header is already time-correct.
//
// ---------------------------------------------------------------------------
// Why the frame still carries three timestamps
// ---------------------------------------------------------------------------
// The recorder has to put video and hand pose on ONE timeline. The telemetry
// lines are stamped with System.Diagnostics.Stopwatch (arbitrary epoch);
// PassthroughCameraAccess stamps frames on the Unix epoch. Sampling both at the
// same instant lets the PC express the capture instant in the Stopwatch domain:
//
//     device_ts = send_ns - (host_cam_ns - capture_ns)
//
// Without it the video is offset from the pose by the passthrough pipeline's
// latency — Meta documents 20–40 ms, and it varies — which is several frames of
// hand motion and cannot be removed afterwards.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Meta.XR;
using UnityEngine;
using UnityEngine.Android;

public class PassthroughStreamer : MonoBehaviour
{
    [Header("Camera")]
    [Tooltip("PassthroughCameraAccess component (MRUK v81+).")]
    [SerializeField] private PassthroughCameraAccess m_cameraAccess;

    [Header("Network")]
    [Tooltip("Video port. Needs its own: adb reverse tcp:8001 tcp:8001")]
    [SerializeField] private int m_port = 8001;

    [Header("Capture")]
    [Tooltip("Frames per second to encode and send. 10 is plenty for tag work.")]
    [Range(1f, 30f)][SerializeField] private float m_captureHz = 10f;

    [Tooltip("JPEG quality. 80 is visually clean and roughly halves 95's size.")]
    [Range(40, 100)][SerializeField] private int m_quality = 80;

    [Tooltip("Frames buffered for the sender thread before new ones are dropped.")]
    [SerializeField] private int m_queueDepth = 4;

    // --- protocol constants (docs/quest-app-protocol.md §2.1) ---------------
    private const int HeaderSize = 92;
    private const ushort ProtocolVersion = 1;
    private const ushort FlagIntrinsicsValid = 1 << 0;
    private static readonly byte[] Magic = { (byte)'H', (byte)'T', (byte)'S', (byte)'V' };

    // Horizon OS v74+. HEADSET_CAMERA rather than android.permission.CAMERA:
    // the latter would also grant the avatar camera, which this never uses.
    private const string CameraPermission = "horizonos.permission.HEADSET_CAMERA";

    private static readonly double TicksToNs = 1_000_000_000.0 / Stopwatch.Frequency;

    //: One DateTime tick is 100 ns. Used to put Timestamp and UtcNow — both on
    //: the Unix epoch — into the nanoseconds the wire format carries.
    private const long NsPerTick = 100L;

    private TcpClient _tcp;
    private NetworkStream _stream;
    private Thread _sender;
    private readonly BlockingCollection<byte[]> _outbox =
        new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>());

    private uint _seq;
    private float _timer;
    private volatile bool _running;
    private bool _permissionRequested;

    // Diagnostics surfaced on the in-headset HUD, because a video channel that
    // silently sends nothing is the most likely failure and the least visible.
    public int FramesSent { get; private set; }
    public int FramesDropped { get; private set; }
    public int FramesSkippedStale { get; private set; }
    public string LastError { get; private set; } = "";

    /// <summary>AppManager's Camera toggle is on AND the app is streaming.</summary>
    private bool ShouldRun =>
        AppManager.Instance != null &&
        AppManager.Instance.isStreaming &&
        AppManager.Instance.StreamPassthrough;

    private void OnDestroy() => StopStreaming();

    private void Update()
    {
        if (!ShouldRun)
        {
            if (_running) StopStreaming();
            return;
        }

        if (m_cameraAccess == null)
        {
            LastError = "PassthroughCameraAccess is not wired up in the scene";
            return;
        }

        if (!Permission.HasUserAuthorizedPermission(CameraPermission))
        {
            if (!_permissionRequested)
            {
                _permissionRequested = true;
                Permission.RequestUserPermission(CameraPermission);
            }
            LastError = "waiting for headset-camera permission";
            return;
        }

        if (!_running && !StartStreaming()) return;
        if (!m_cameraAccess.IsPlaying) return;

        _timer += Time.deltaTime;
        if (_timer < 1f / Mathf.Max(1f, m_captureHz)) return;
        _timer = 0f;

        // Encoding the same camera frame twice would put two rows in raw.rrd
        // with different device_ts for one exposure — a duplicate that looks
        // like real data. The component tells us; ask it.
        if (!m_cameraAccess.IsUpdatedThisFrame)
        {
            FramesSkippedStale++;
            return;
        }

        CaptureAndQueue();
    }

    // -----------------------------------------------------------------------
    // capture
    // -----------------------------------------------------------------------
    private void CaptureAndQueue()
    {
        // GetTexture() hands back the component's own Texture2D, already
        // Apply()-ed, so this encodes directly off it. No readback, no blit,
        // no scratch texture.
        if (!(m_cameraAccess.GetTexture() is Texture2D texture))
        {
            LastError = "camera texture unavailable";
            return;
        }

        // Read the two clocks as close together as possible, and read them
        // BEFORE the encode: the encode takes milliseconds and would otherwise
        // be charged to the pipeline latency.
        var captureNs = ToUnixNs(m_cameraAccess.Timestamp);
        var hostCamNs = ToUnixNs(DateTime.UtcNow);
        var sendNs = (ulong)(Stopwatch.GetTimestamp() * TicksToNs);

        // Already resolved at the capture timestamp by MRUK — this is not the
        // pose "now", which is what makes the frame self-describing.
        var pose = m_cameraAccess.GetCameraPose();

        byte[] jpeg;
        try
        {
            jpeg = texture.EncodeToJPG(m_quality);
        }
        catch (Exception ex)
        {
            LastError = "encode failed: " + ex.Message;
            return;
        }
        if (jpeg == null || jpeg.Length == 0) return;

        var intrinsics = TryGetIntrinsics(out var intrinsicsValid);
        var frame = BuildFrame(_seq++, captureNs, hostCamNs, sendNs,
                               pose, intrinsics, intrinsicsValid, jpeg);

        // Bounded by hand: BlockingCollection's own bound would BLOCK Update(),
        // which is the one thing that must not happen — a stalled Update() is
        // dropped HAND POSE, and that is the stream being protected. A dropped
        // video frame is visible to the PC as a gap in the sequence numbers.
        if (_outbox.Count >= m_queueDepth)
        {
            FramesDropped++;
            return;
        }
        _outbox.Add(frame);
    }

    /// <summary>A Unix-epoch DateTime to nanoseconds since that epoch.</summary>
    /// <remarks>
    /// Both <c>PassthroughCameraAccess.Timestamp</c> and <c>DateTime.UtcNow</c>
    /// are on the Unix epoch, so their difference is the pipeline latency and
    /// needs no JNI, no monotonic clock, and no assumption about which Android
    /// clock the camera uses.
    /// </remarks>
    private static ulong ToUnixNs(DateTime t)
    {
        var ticks = (t - DateTime.UnixEpoch).Ticks;
        return ticks <= 0 ? 0UL : (ulong)ticks * NsPerTick;
    }

    private float[] TryGetIntrinsics(out bool valid)
    {
        valid = false;
        try
        {
            var intr = m_cameraAccess.Intrinsics;
            var res = m_cameraAccess.CurrentResolution;
            var values = new[]
            {
                intr.FocalLength.x, intr.FocalLength.y,
                intr.PrincipalPoint.x, intr.PrincipalPoint.y,
                (float)res.x, (float)res.y,
            };
            // Zeros mean "not published yet" — true for a frame or two after
            // start and after a resolution change. Sending them with the valid
            // flag set would describe a camera with no focal length.
            valid = values[0] > 1f && values[1] > 1f && res.x > 0 && res.y > 0;
            return values;
        }
        catch
        {
            return new float[6];
        }
    }

    // -----------------------------------------------------------------------
    // wire format (docs/quest-app-protocol.md §2.1)
    // -----------------------------------------------------------------------
    private static byte[] BuildFrame(
        uint seq, ulong captureNs, ulong hostCamNs, ulong sendNs,
        Pose pose, float[] intrinsics, bool intrinsicsValid, byte[] jpeg)
    {
        var buffer = new byte[HeaderSize + jpeg.Length];
        using (var ms = new MemoryStream(buffer))
        using (var w = new BinaryWriter(ms))
        {
            // BinaryWriter is little-endian on every platform Unity targets,
            // which is what the "<" in the Python struct format expects.
            w.Write(Magic);                                    //  0  4
            w.Write(ProtocolVersion);                          //  4  2
            w.Write((ushort)(intrinsicsValid ? FlagIntrinsicsValid : 0)); // 6 2
            w.Write(seq);                                      //  8  4
            w.Write(captureNs);                                // 12  8
            w.Write(hostCamNs);                                // 20  8
            w.Write(sendNs);                                   // 28  8

            // Unity left-handed, deliberately unconverted: the wrist and head
            // poses go out in the same convention and the PC converts all three
            // with one function. Converting here would mirror the camera
            // against the hand it is meant to be measured with.
            w.Write(pose.position.x);                          // 36 28
            w.Write(pose.position.y);
            w.Write(pose.position.z);
            w.Write(pose.rotation.x);
            w.Write(pose.rotation.y);
            w.Write(pose.rotation.z);
            w.Write(pose.rotation.w);

            for (var i = 0; i < 6; i++)                        // 64 24
                w.Write(intrinsics != null && i < intrinsics.Length ? intrinsics[i] : 0f);

            w.Write((uint)jpeg.Length);                        // 88  4
        }
        Buffer.BlockCopy(jpeg, 0, buffer, HeaderSize, jpeg.Length);
        return buffer;
    }

    // -----------------------------------------------------------------------
    // transport
    // -----------------------------------------------------------------------
    private bool StartStreaming()
    {
        var ip = AppManager.Instance.ServerIP;
        try
        {
            _tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, SendTimeout = 2000 };
            _tcp.Connect(ip, m_port);
            _stream = _tcp.GetStream();
        }
        catch (Exception ex)
        {
            LastError = $"video connect to {ip}:{m_port} failed: {ex.Message}";
            CloseSocket();
            // Not fatal for the app: telemetry keeps streaming without video,
            // and the recorder reports the camera as "not sending" — a state an
            // operator can act on, rather than an ended session.
            return false;
        }

        _running = true;
        LastError = "";
        _sender = new Thread(SenderLoop) { IsBackground = true, Name = "hts-video-sender" };
        _sender.Start();
        return true;
    }

    private void SenderLoop()
    {
        try
        {
            while (_running)
            {
                if (!_outbox.TryTake(out var frame, 250)) continue;
                _stream.Write(frame, 0, frame.Length);
                FramesSent++;
            }
        }
        catch (Exception ex)
        {
            LastError = "video send failed: " + ex.Message;
            _running = false;
        }
    }

    public void StopStreaming()
    {
        _running = false;
        var sender = _sender;
        _sender = null;
        if (sender != null && sender.IsAlive) sender.Join(500);
        while (_outbox.TryTake(out _)) { }
        CloseSocket();
    }

    private void CloseSocket()
    {
        try { _stream?.Close(); } catch { }
        try { _tcp?.Close(); } catch { }
        _stream = null;
        _tcp = null;
    }

    // -----------------------------------------------------------------------
    // runtime reconfiguration, driven from the PC (protocol §3)
    // -----------------------------------------------------------------------
    /// <summary>`!cmd video res=1280x960 fps=10 quality=80`</summary>
    public void Configure(int width, int height, float fps, int quality)
    {
        if (fps > 0) m_captureHz = Mathf.Clamp(fps, 1f, 30f);
        if (quality > 0) m_quality = Mathf.Clamp(quality, 40, 100);
        if (width > 0 && height > 0 && m_cameraAccess != null)
        {
            // A resolution change restarts the camera, so the intrinsics go
            // stale for a frame or two — TryGetIntrinsics clears the valid flag
            // until they come back and the PC keeps the last good set.
            m_cameraAccess.RequestedResolution = new Vector2Int(width, height);
        }
    }

    public string StatusLine()
    {
        return $"video {(ShouldRun ? "on" : "off")} sent={FramesSent} " +
               $"dropped={FramesDropped} stale={FramesSkippedStale} q={_outbox.Count}" +
               (string.IsNullOrEmpty(LastError) ? "" : $"\n{LastError}");
    }
}
