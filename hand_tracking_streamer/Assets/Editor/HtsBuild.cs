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
        // information. Left is arbitrary but must be stable across sessions,
        // because the recorded intrinsics and extrinsics belong to whichever
        // one this is.
        var camera = FindComponentInScene<PassthroughCameraAccess>(scene);
        if (camera == null)
        {
            camera = streamer.gameObject.AddComponent<PassthroughCameraAccess>();
            camera.CameraPosition = PassthroughCameraAccess.CameraPositionType.Left;
            Log("added PassthroughCameraAccess (Left)");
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
        if (camera.CameraPosition != PassthroughCameraAccess.CameraPositionType.Left)
        {
            camera.CameraPosition = PassthroughCameraAccess.CameraPositionType.Left;
            Log("set CameraPosition Left");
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
            so.ApplyModifiedPropertiesWithoutUndo();
            Log("wired PassthroughStreamer.m_cameraAccess");
            changed = true;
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
        WireScene();
        BuildApk();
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
