// PassthroughStreamer.cs — the video channel of the forked Hand Tracking Streamer.
//
// Drop into hand_tracking_streamer/Assets/Scripts/ and attach to one GameObject
// in the scene. Wire `m_cameraAccess` to a PassthroughCameraAccess component
// (MRUK v81+); everything else has a working default.
//
// Wire format: docs/quest-app-protocol.md §2. The 92-byte header written by
// BuildHeader() is mirrored, byte for byte, by
// quest/passthrough_stream.py::decode_header — there is no runtime negotiation,
// so the two change together or not at all.
//
// ---------------------------------------------------------------------------
// Why the frame carries three timestamps
// ---------------------------------------------------------------------------
// The recorder has to put video and hand pose on ONE timeline. The telemetry
// lines are stamped with System.Diagnostics.Stopwatch; PassthroughCameraAccess
// stamps frames with the Android camera clock. Those are different clocks with
// different epochs, so the PC cannot relate them by looking at either alone.
//
// Sampling BOTH clocks at the same instant (SampleClocks below) lets the PC
// compute the capture instant in the Stopwatch domain exactly:
//
//     device_ts = send_ns - (host_cam_ns - capture_ns)
//
// Without this the video is offset from the pose by the passthrough pipeline's
// latency — tens of milliseconds, and variable — which is several frames of
// hand motion and cannot be removed afterwards.
//
// ---------------------------------------------------------------------------
// Why capture is throttled and encoding is off the main thread
// ---------------------------------------------------------------------------
// Readback (GetPixels32) and EncodeToJPG are both main-thread costs on a
// standalone headset, competing with the render thread and with Meta's own hand
// tracking. Two mitigations, in order of importance:
//
//   1. Rate. captureHz defaults to 10, not 30. The band does not move on the
//      arm, so what a tag stream needs is enough independent looks across a
//      session, not temporal resolution. Halving the rate halves both the CPU
//      cost and the USB bandwidth competing with the pose stream.
//   2. The socket write happens on a worker thread behind a bounded queue, so a
//      slow link stalls the queue and drops frames instead of stalling Update().
//      Dropping is correct here: a dropped frame is a gap the PC can see in the
//      sequence numbers, whereas a stalled Update() is dropped HAND POSE, which
//      is the stream we are protecting.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Meta.XR.MRUtilityKit;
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

    private const string CameraPermission = "horizonos.permission.HEADSET_CAMERA";

    private static readonly double TicksToNs = 1_000_000_000.0 / Stopwatch.Frequency;

    private TcpClient _tcp;
    private NetworkStream _stream;
    private Thread _sender;
    private readonly BlockingCollection<byte[]> _outbox =
        new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>());

    private Texture2D _readback;
    private AndroidJavaClass _systemClock;
    private uint _seq;
    private float _timer;
    private volatile bool _running;
    private bool _permissionAsked;

    // Diagnostics surfaced on the in-headset HUD, because a video channel that
    // silently sends nothing is the most likely failure and the least visible.
    public int FramesSent { get; private set; }
    public int FramesDropped { get; private set; }
    public string LastError { get; private set; } = "";

    /// <summary>Whether AppManager's Camera toggle is on AND we are streaming.</summary>
    private bool ShouldRun =>
        AppManager.Instance != null &&
        AppManager.Instance.isStreaming &&
        AppManager.Instance.StreamPassthrough;

    private void Start()
    {
        // Cached: this is a JNI class lookup, and SampleClocks runs per frame.
        _systemClock = new AndroidJavaClass("android.os.SystemClock");
    }

    private void OnDestroy()
    {
        StopStreaming();
        _systemClock?.Dispose();
    }

    private void Update()
    {
        if (!ShouldRun)
        {
            if (_running) StopStreaming();
            return;
        }

        if (!_permissionAsked)
        {
            _permissionAsked = true;
            // Quest 3 / 3S only, Horizon OS v74+. Without this the camera never
            // starts and every frame below is skipped — silently, which is why
            // LastError is surfaced to the HUD.
            if (!Permission.HasUserAuthorizedPermission(CameraPermission))
            {
                Permission.RequestUserPermission(CameraPermission);
                LastError = "waiting for headset-camera permission";
                return;
            }
        }

        if (!Permission.HasUserAuthorizedPermission(CameraPermission))
        {
            LastError = "headset-camera permission denied";
            return;
        }

        if (m_cameraAccess == null)
        {
            LastError = "PassthroughCameraAccess is not wired up in the scene";
            return;
        }

        if (!_running && !StartStreaming()) return;
        if (!m_cameraAccess.IsPlaying) return;

        _timer += Time.deltaTime;
        if (_timer < 1f / Mathf.Max(1f, m_captureHz)) return;
        _timer = 0f;

        CaptureAndQueue();
    }

    // -----------------------------------------------------------------------
    // capture
    // -----------------------------------------------------------------------
    private void CaptureAndQueue()
    {
        var texture = m_cameraAccess.GetTexture();
        if (texture == null) return;

        // IMPORTANT: the pose must be read as close as possible to the frame
        // that is being encoded. GetCameraPose() returns the pose for the
        // current timestamp, so reading it later — after the JPEG encode, say —
        // would attach a pose taken tens of milliseconds after the pixels.
        var pose = m_cameraAccess.GetCameraPose();
        var captureNs = (ulong)m_cameraAccess.Timestamp;
        SampleClocks(out var hostCamNs, out var sendNs);

        byte[] jpeg;
        try
        {
            jpeg = EncodeJpeg(texture);
        }
        catch (Exception ex)
        {
            LastError = "encode failed: " + ex.Message;
            return;
        }
        if (jpeg == null || jpeg.Length == 0) return;

        var intrinsics = TryGetIntrinsics(out var ok);
        var frame = BuildFrame(_seq++, captureNs, hostCamNs, sendNs, pose, intrinsics, ok, jpeg);

        // Bounded by hand: BlockingCollection's own bound would BLOCK Update(),
        // which is the one thing that must not happen. Dropping the newest
        // frame keeps the queue's contents contiguous and the drop visible to
        // the PC as a sequence gap.
        if (_outbox.Count >= m_queueDepth)
        {
            FramesDropped++;
            return;
        }
        _outbox.Add(frame);
    }

    private byte[] EncodeJpeg(Texture texture)
    {
        var w = texture.width;
        var h = texture.height;
        if (_readback == null || _readback.width != w || _readback.height != h)
        {
            if (_readback != null) Destroy(_readback);
            _readback = new Texture2D(w, h, TextureFormat.RGB24, false);
        }

        if (texture is WebCamTexture webcam)
        {
            // WebCamTexture pixels are already CPU-side; no GPU readback stall.
            _readback.SetPixels32(webcam.GetPixels32());
        }
        else if (texture is Texture2D tex2d)
        {
            _readback.SetPixels32(tex2d.GetPixels32());
        }
        else
        {
            // A GPU-only texture: bounce through a RenderTexture. This is the
            // expensive path (a full pipeline stall) — if the profiler shows it,
            // the fix is to lower m_captureHz, not to raise it.
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
            Graphics.Blit(texture, rt);
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            _readback.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
        }

        _readback.Apply(false);
        return _readback.EncodeToJPG(m_quality);
    }

    /// <summary>
    /// Read the camera clock and the telemetry clock at the same instant.
    /// This pair is what lets the PC express a capture time in the pose
    /// stream's clock; see the header comment.
    /// </summary>
    private void SampleClocks(out ulong hostCamNs, out ulong sendNs)
    {
        long realtime = 0;
        try
        {
            realtime = _systemClock.CallStatic<long>("elapsedRealtimeNanos");
        }
        catch
        {
            // Not fatal. The PC sanity-checks the derived latency and falls back
            // to send_ns when it is absurd, which is what a zero here produces.
        }
        hostCamNs = (ulong)realtime;
        sendNs = (ulong)(Stopwatch.GetTimestamp() * TicksToNs);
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
            // Zeros mean "not published yet", which happens for a frame or two
            // after start and after a resolution change. Sending them with the
            // valid flag set would describe a camera with no focal length.
            valid = values[0] > 1f && values[1] > 1f;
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
            // poses go out in the same convention, and the PC converts all
            // three with one function. Converting here would mirror the camera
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
            // Not a fatal error for the app: telemetry keeps streaming without
            // video. The recorder reports the camera as "not sending", which is
            // a state an operator can act on, rather than ending the session.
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
            StartCoroutine(ApplyResolution(width, height));
        }
    }

    private IEnumerator ApplyResolution(int width, int height)
    {
        // A resolution change restarts the camera, so the intrinsics go stale
        // for a frame or two — TryGetIntrinsics clears the valid flag until
        // they come back, and the PC keeps the last good set.
        m_cameraAccess.RequestedResolution = new Vector2Int(width, height);
        yield return null;
    }

    public string StatusLine()
    {
        return $"video {(ShouldRun ? "on" : "off")} sent={FramesSent} " +
               $"dropped={FramesDropped} q={_outbox.Count}" +
               (string.IsNullOrEmpty(LastError) ? "" : $"\n{LastError}");
    }
}
