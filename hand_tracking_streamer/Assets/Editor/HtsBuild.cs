// HtsBuild.cs — scriptable scene wiring and APK build for the forked streamer.
//
// Exists so the setup is reproducible instead of a remembered sequence of
// clicks. Every step below is something a person would otherwise do by
// drag-and-drop, and would have to redo from scratch after a fresh clone, a
// Library wipe, or on a second machine.
//
// Run headless (Unity must be CLOSED — batchmode cannot take the project lock
// while the editor holds it):
//
//   UNITY=/Applications/Unity/Hub/Editor/6000.0.80f1/Unity.app/Contents/MacOS/Unity
//   "$UNITY" -batchmode -quit -nographics \
//       -projectPath <project> -logFile - \
//       -executeMethod HtsBuild.WireScene
//
//   "$UNITY" -batchmode -quit \
//       -projectPath <project> -buildTarget Android -logFile - \
//       -executeMethod HtsBuild.BuildApk
//
// BuildApk is deliberately NOT -nographics: an Android player build needs a
// graphics device to compile shader variants.

using System;
using System.IO;
using System.Linq;
using Meta.XR;
using UnityEditor;
using UnityEditor.Build;              // NamedBuildTarget
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class HtsBuild
{
    private const string ScenePath = "Assets/Scenes/Scene.unity";
    private const string ApkName = "hand_tracking_streamer_forked.apk";

    /// <summary>Package id. Must differ from the store build's
    /// com.wengmister.handtrackingstreamer, or `adb install` fails on a
    /// signature mismatch and the reference app has to be uninstalled.</summary>
    private const string PackageId = "com.yang.hts_forked";

    //: Passthrough capture size. See WireScene for why it is 1280x1280.
    private static readonly Vector2Int CameraResolution = new Vector2Int(1280, 1280);

    //: Capture rate the build ships with: the camera's own 60 Hz, now that the
    //: encode runs on EncoderThreads workers instead of the main thread.
    //: Whether the headset sustains it is for the headset to say — the app
    //: reports achieved rate, encode cost and drop count, and `!cmd video
    //: fps=30` backs off without a rebuild.
    private const float CaptureHz = 60f;

    //: JPEG quality. 80 is visually clean and roughly halves 95's byte count.
    private const int CaptureQuality = 80;

    //: Which passthrough camera to open. RIGHT because the band goes on the
    //: right wrist: the nearer camera sees the tag at less of an angle, and a
    //: tag viewed obliquely loses corner precision before it loses detection.
    //: The two are 64 mm apart so the difference is small, but it is free.
    //:
    //: Not baked in — `!cmd video camera=left|right` switches it at runtime, so
    //: changing wrists costs a command rather than a rebuild. This is only the
    //: value the APK starts with.
    private const PassthroughCameraAccess.CameraPositionType CameraSide =
        PassthroughCameraAccess.CameraPositionType.Right;

    /// <summary>Set a serialized float, reporting whether it changed.</summary>
    private static bool SetFloat(SerializedObject so, string path, float value)
    {
        var p = so.FindProperty(path);
        if (p == null) throw new Exception($"PassthroughStreamer has no {path} field");
        if (Mathf.Approximately(p.floatValue, value)) return false;
        Log($"set {path} {p.floatValue} -> {value}");
        p.floatValue = value;
        return true;
    }

    /// <summary>Set a serialized bool, reporting whether it changed.</summary>
    private static bool SetBool(SerializedObject so, string path, bool value)
    {
        var p = so.FindProperty(path);
        if (p == null) throw new Exception($"{so.targetObject.GetType().Name} has no {path} field");
        if (p.boolValue == value) return false;
        Log($"set {path} {p.boolValue} -> {value}");
        p.boolValue = value;
        return true;
    }

    /// <summary>Set a serialized int, reporting whether it changed.</summary>
    private static bool SetInt(SerializedObject so, string path, int value)
    {
        var p = so.FindProperty(path);
        if (p == null) throw new Exception($"PassthroughStreamer has no {path} field");
        if (p.intValue == value) return false;
        Log($"set {path} {p.intValue} -> {value}");
        p.intValue = value;
        return true;
    }

    // -----------------------------------------------------------------------
    // scene wiring
    // -----------------------------------------------------------------------
    /// <summary>
    /// Add PassthroughStreamer + PassthroughCameraAccess + ControlChannel to the
    /// scene and connect them. Idempotent — safe to re-run.
    /// </summary>
    public static void WireScene()
    {
        var scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        var changed = false;

        // --- ControlChannel, alongside AppManager --------------------------
        var appManager = FindComponentInScene<AppManager>(scene);
        if (appManager == null)
            throw new Exception($"No AppManager in {ScenePath}; scene layout changed?");

        if (appManager.GetComponent<ControlChannel>() == null)
        {
            appManager.gameObject.AddComponent<ControlChannel>();
            Log($"added ControlChannel to '{appManager.gameObject.name}'");
            changed = true;
        }

        // --- PassthroughStreamer on its own object -------------------------
        var streamer = FindComponentInScene<PassthroughStreamer>(scene);
        if (streamer == null)
        {
            var go = new GameObject("PassthroughStreamer");
            SceneManager.MoveGameObjectToScene(go, scene);
            streamer = go.AddComponent<PassthroughStreamer>();
            Log("created GameObject 'PassthroughStreamer'");
            changed = true;
        }

        // --- the camera itself ---------------------------------------------
        // One PassthroughCameraAccess = one physical camera. A single camera is
        // all a planar tag of known size needs; stereo would add cost and no
        // information. Which one is CameraSide above, and whichever it is must
        // be recorded, because the intrinsics and the lens offset belong to that
        // camera — meta.json stores them per session for exactly this reason.
        var camera = FindComponentInScene<PassthroughCameraAccess>(scene);
        if (camera == null)
        {
            camera = streamer.gameObject.AddComponent<PassthroughCameraAccess>();
            camera.CameraPosition = CameraSide;
            Log($"added PassthroughCameraAccess ({CameraSide})");
            changed = true;
        }

        // Enforced on every wire, not just on creation: the scene was first
        // built asking for 1280x960 and an already-serialized component would
        // otherwise keep that forever.
        //
        // 1280x1280 is the full sensor (HzOS v83+). Measured on this headset,
        // fx = fy = 868.165 px, so the vertical field of view goes from 57.9°
        // at 1280x960 to 72.8° here — the difference between the wrist leaving
        // frame when you look down at your hand and it staying in. It also
        // makes the sensor crop the identity, which removes the rescale in
        // PassthroughStreamer.ToImageSpaceIntrinsics from the error budget.
        // MRUK falls back to the nearest supported size with a warning if an
        // older OS cannot do it.
        if (camera.RequestedResolution != CameraResolution)
        {
            camera.RequestedResolution = CameraResolution;
            Log($"set RequestedResolution {CameraResolution.x}x{CameraResolution.y}");
            changed = true;
        }
        if (camera.CameraPosition != CameraSide)
        {
            camera.CameraPosition = CameraSide;
            Log($"set CameraPosition {CameraSide}");
            changed = true;
        }

        // --- connect the serialized reference -------------------------------
        var so = new SerializedObject(streamer);
        var prop = so.FindProperty("m_cameraAccess");
        if (prop == null)
            throw new Exception("PassthroughStreamer has no m_cameraAccess field");
        if (prop.objectReferenceValue != camera)
        {
            prop.objectReferenceValue = camera;
            Log("wired PassthroughStreamer.m_cameraAccess");
            changed = true;
        }

        // --- and the capture settings ---------------------------------------
        // Serialized fields shadow their C# initialisers forever: the scene was
        // saved when the default was 10 Hz, so raising the default in
        // PassthroughStreamer.cs changed nothing at all on device. That cost a
        // whole build cycle to notice, because the code and the running app
        // disagreed and only the app was right.
        //
        // Anything the build is supposed to guarantee therefore has to be
        // asserted here, not merely defaulted in the component.
        if (SetFloat(so, "m_captureHz", CaptureHz)) changed = true;
        if (SetInt(so, "m_quality", CaptureQuality)) changed = true;
        so.ApplyModifiedPropertiesWithoutUndo();

        // --- in-headset behaviour --------------------------------------------
        // Both of these are serialized in the scene, so setting them in C# alone
        // would change nothing on device — the same trap m_captureHz fell into.
        var appSo = new SerializedObject(appManager);
        if (SetBool(appSo, "autoStartStreaming", true)) changed = true;
        appSo.ApplyModifiedPropertiesWithoutUndo();

        var recenter = FindComponentInScene<MenuRecenter>(scene);
        if (recenter == null)
        {
            Log("WARNING: no MenuRecenter in the scene; the menu will not follow the head");
        }
        else
        {
            var menuSo = new SerializedObject(recenter);
            if (SetBool(menuSo, "follow", true)) changed = true;
            menuSo.ApplyModifiedPropertiesWithoutUndo();
        }

        if (changed)
        {
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            Log("scene saved");
        }
        else
        {
            Log("scene already wired; nothing to do");
        }

        // The Camera menu toggle is left unwired on purpose — building UI into
        // an existing canvas from script is fragile. AppManager.StreamPassthrough
        // falls back to passthroughDefault (true) when no toggle is assigned, so
        // the camera runs regardless, and the PC can still switch it with
        // `!cmd video on|off`.
    }

    // -----------------------------------------------------------------------
    // player settings + build
    // -----------------------------------------------------------------------
    public static void ConfigurePlayer()
    {
        var group = BuildTargetGroup.Android;
        var target = NamedBuildTarget.FromBuildTargetGroup(group);

        PlayerSettings.SetApplicationIdentifier(target, PackageId);

        // Verified already correct on this project, but set explicitly so a
        // fresh clone does not depend on inherited state.
        //
        // minSdk 32 is what the Passthrough Camera API requires. It is only a
        // manifest attribute, so the android-32 platform does not have to be
        // installed for it.
        PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel32;

        // targetSdk drives compileSdkVersion, and THAT needs the platform on
        // disk. The project inherited target=32, which Unity's bundled SDK does
        // not ship (it has 34/35/36 only), so Gradle tried to download it and
        // died on unaccepted SDK licences:
        //
        //   Failed to install the following Android SDK packages as some
        //   licences have not been accepted.  platforms;android-32
        //
        // Targeting 34 uses what is already installed — no download, no licence
        // prompt — and matches the headset, which runs Android 14 / API 34.
        // Accepting Google's SDK licences non-interactively would work too, but
        // that is a legal agreement and not something a build script should
        // click through on someone's behalf.
        PlayerSettings.Android.targetSdkVersion = AndroidSdkVersions.AndroidApiLevel34;

        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        PlayerSettings.SetScriptingBackend(target, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.Android,
            new[] { UnityEngine.Rendering.GraphicsDeviceType.Vulkan });

        // The two splash screens the Meta Project Setup Tool flags for MR apps.
        PlayerSettings.SplashScreen.show = false;
        PlayerSettings.virtualRealitySplashScreen = null;

        AssetDatabase.SaveAssets();
        Log($"player configured: {PackageId}, minSdk 32, ARM64, IL2CPP, Vulkan");
    }

    public static void BuildApk()
    {
        ConfigurePlayer();

        var outDir = Path.Combine(Directory.GetCurrentDirectory(), "Builds");
        Directory.CreateDirectory(outDir);
        var outPath = Path.Combine(outDir, ApkName);

        var options = new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = outPath,
            target = BuildTarget.Android,
            targetGroup = BuildTargetGroup.Android,
            options = BuildOptions.Development | BuildOptions.AllowDebugging,
        };

        var report = BuildPipeline.BuildPlayer(options);
        var summary = report.summary;
        Log($"build {summary.result} — {summary.totalSize / (1024 * 1024)} MB, " +
            $"{summary.totalErrors} errors, {summary.totalWarnings} warnings");

        if (summary.result != BuildResult.Succeeded)
        {
            foreach (var step in report.steps)
                foreach (var msg in step.messages.Where(m =>
                             m.type == LogType.Error || m.type == LogType.Exception))
                    Debug.LogError($"[{step.name}] {msg.content}");
            EditorApplication.Exit(1);
        }

        Log($"APK: {outPath}");
    }

    /// <summary>WireScene then BuildApk, for a single headless invocation.</summary>
    public static void WireAndBuild()
    {
        PurgeCloudDuplicates();
        WireScene();
        BuildApk();
    }

    /// <summary>Delete "name 2.ext" copies iCloud Drive leaves in Library/.</summary>
    /// <remarks>
    /// This project lives under ~/Desktop, which macOS syncs to iCloud Drive by
    /// default. When iCloud sees a file change twice before it can reconcile,
    /// it keeps both and names the second one "whatever 2.ext". A build rewrites
    /// thousands of files inside Library/ in seconds, so it produces these
    /// constantly — 1054 of them were found in one sweep on 2026-07-27.
    ///
    /// They break the build twice over, and neither failure names its cause:
    ///
    ///   * Gradle rejects them as resources, because an Android resource name
    ///     may contain only a-z, 0-9 and _ — the space is illegal:
    ///       "network_sec_config 2.xml: ' ' is not a valid file-based resource
    ///        name character"
    ///   * IL2CPP fails with the famously unhelpful "IL2CPP error (no further
    ///     information about what managed code was being converted is
    ///     available)" when duplicate .pdb/.json copies land beside the
    ///     assemblies in Il2CppBackup/Managed/.
    ///
    /// Everything under Library/ is generated, so deleting these is safe; the
    /// real fix is to move the checkout somewhere unsynced, which is why
    /// this logs loudly rather than cleaning up in silence.
    /// </remarks>
    private static void PurgeCloudDuplicates()
    {
        var root = Path.Combine(Directory.GetCurrentDirectory(), "Library");
        if (!Directory.Exists(root)) return;

        var doomed = Directory.EnumerateFiles(root, "* *", SearchOption.AllDirectories)
            .Where(IsCloudDuplicate)
            .ToList();
        if (doomed.Count == 0) return;

        var failed = 0;
        foreach (var path in doomed)
        {
            try { File.Delete(path); }
            catch (Exception) { failed++; }
        }
        Log($"removed {doomed.Count - failed} iCloud duplicate file(s) from Library/ " +
            $"(e.g. {Path.GetFileName(doomed[0])}). This project is on a synced " +
            $"folder; move it off ~/Desktop to stop this recurring.");
        if (failed > 0) Log($"  ...{failed} could not be deleted");
    }

    /// <summary>True only for a real iCloud copy: "foo 2.pdb" beside "foo.pdb".</summary>
    /// <remarks>
    /// The obvious test — "ends with a space and digits" — is too greedy, and
    /// this caught it doing damage: it deleted a Unity package sample called
    /// "Unity Animated Genart 2020.webm", where 2020 is a year, not a copy
    /// index. Harmless there because PackageCache is re-resolved, but the same
    /// rule would happily eat a real file elsewhere.
    ///
    /// So two conditions instead, both required:
    ///   * the suffix is a small counter (iCloud numbers copies 2, 3, 4 …), and
    ///   * **the original exists next to it**, which is what actually makes it
    ///     a duplicate rather than a file whose name merely ends in a number.
    /// </remarks>
    private static bool IsCloudDuplicate(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var space = name.LastIndexOf(' ');
        if (space <= 0 || space == name.Length - 1) return false;

        var suffix = name.Substring(space + 1);
        if (!int.TryParse(suffix, out var index) || index < 2 || index > 50) return false;
        if (suffix.Length > 1 && suffix[0] == '0') return false;      // "foo 02"

        var original = name.Substring(0, space) + Path.GetExtension(path);
        return File.Exists(Path.Combine(Path.GetDirectoryName(path) ?? "", original));
    }

    // -----------------------------------------------------------------------
    private static T FindComponentInScene<T>(Scene scene) where T : Component
    {
        foreach (var root in scene.GetRootGameObjects())
        {
            var found = root.GetComponentInChildren<T>(true);
            if (found != null) return found;
        }
        return null;
    }

    private static void Log(string message) => Debug.Log($"[HtsBuild] {message}");
}
