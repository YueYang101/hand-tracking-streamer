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
using System.Text.RegularExpressions;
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
    // the MuJoCo downlink
    // -----------------------------------------------------------------------
    private const string SimRootName = "SimulationRoot";
    private const string SimLinkName = "SimStateLink";
    private const string TriadName = "AxisTriad";
    private const string ManifestAssetPath = "Assets/Resources/sim_manifest.json";

    /// <summary>
    /// Add the downlink: a world root, the receiver/applier pair, a permanent
    /// axis triad, and a placeholder for each body the manifest names.
    /// Idempotent — safe to re-run.
    /// </summary>
    /// <remarks>
    /// Scripted for the same reason WireScene is, plus one specific to this
    /// half: the most important thing here is *where SimulationRoot goes*, and
    /// getting it wrong is invisible. Parented under the camera the simulated
    /// world becomes a HUD — no motion parallax, and leaning in pushes the
    /// table away, which is exactly the depth cue this whole VR front end
    /// exists to provide. SimulationRootController.Awake refuses to run in that
    /// case, but never creating it wrongly is better than catching it.
    /// </remarks>
    public static void WireVrScene()
    {
        var scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        var changed = false;

        // --- the world root ---------------------------------------------------
        var root = GameObject.Find(SimRootName);
        if (root == null)
        {
            root = new GameObject(SimRootName);
            SceneManager.MoveGameObjectToScene(root, scene);
            Log($"created '{SimRootName}' at the scene root");
            changed = true;
        }
        if (root.transform.parent != null)
        {
            root.transform.SetParent(null, true);
            Log($"moved '{SimRootName}' back to the scene root");
            changed = true;
        }

        var rootCtl = root.GetComponent<SimulationRootController>();
        if (rootCtl == null)
        {
            rootCtl = root.AddComponent<SimulationRootController>();
            Log("added SimulationRootController");
            changed = true;
        }
        var mainCamera = Camera.main;
        if (mainCamera == null)
        {
            Log("WARNING: no Camera.main; seated calibration will have no head to read");
        }
        else if (rootCtl.head != mainCamera.transform)
        {
            rootCtl.head = mainCamera.transform;
            Log($"wired SimulationRootController.head -> '{mainCamera.name}'");
            changed = true;
        }

        if (EnsureTriad(root.transform, scene)) changed = true;

        // --- receiver + applier ------------------------------------------------
        var link = GameObject.Find(SimLinkName);
        if (link == null)
        {
            link = new GameObject(SimLinkName);
            SceneManager.MoveGameObjectToScene(link, scene);
            Log($"created '{SimLinkName}'");
            changed = true;
        }
        if (link.GetComponent<SimStateReceiver>() == null)
        {
            link.AddComponent<SimStateReceiver>();
            Log("added SimStateReceiver");
            changed = true;
        }
        var applier = link.GetComponent<SimStateApplier>();
        if (applier == null)
        {
            applier = link.AddComponent<SimStateApplier>();
            Log("added SimStateApplier");
            changed = true;
        }
        if (applier.simulationRoot != root.transform)
        {
            applier.simulationRoot = root.transform;
            Log("wired SimStateApplier.simulationRoot");
            changed = true;
        }
        // Forced, not defaulted. Once a component has been in a saved scene its
        // serialized value wins over the C# field initializer forever — so
        // bumping the wire schema in code and rebuilding would ship an APK that
        // still refuses the new packets, with the scene file the only place
        // saying why. Written on every build, so the compiled constant is the
        // single source of truth.
        if (applier.expectedSchemaVersion != SimStateApplier.WireSchemaVersion)
        {
            Log($"SimStateApplier.expectedSchemaVersion {applier.expectedSchemaVersion}"
              + $" -> {SimStateApplier.WireSchemaVersion} (the scene file was stale)");
            applier.expectedSchemaVersion = SimStateApplier.WireSchemaVersion;
            changed = true;
        }

        // --- the manifest, and a placeholder per body ---------------------------
        var manifest = AssetDatabase.LoadAssetAtPath<TextAsset>(ManifestAssetPath);
        if (manifest == null)
        {
            Log($"WARNING: no manifest at {ManifestAssetPath}. Generate one with\n"
              + "         python3 sim/l20_teleop.py --vr-stream --vr-manifest "
              + "<path>/sim_manifest.json\n"
              + "         drop it there, and re-run. Nothing will move until then.");
        }
        else
        {
            if (applier.manifest != manifest)
            {
                applier.manifest = manifest;
                Log("wired SimStateApplier.manifest");
                changed = true;
            }
            if (EnsureBodyPlaceholders(manifest, root.transform, scene)) changed = true;
            if (ApplyL20Meshes(root.transform)) changed = true;
        }

        // --- immersive VR, not passthrough -------------------------------------
        var immersive = FindComponentInScene<ImmersiveMode>(scene);
        if (immersive == null)
        {
            immersive = link.AddComponent<ImmersiveMode>();
            Log("added ImmersiveMode (starts opaque; `!cmd passthrough on` for MR)");
            changed = true;
        }

        if (changed)
        {
            EditorUtility.SetDirty(rootCtl);
            EditorUtility.SetDirty(applier);
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            Log("scene saved");
        }
        else
        {
            Log("VR scene already wired; nothing to do");
        }
    }

    /// <summary>Three coloured bars of *different lengths* along +x, +y, +z.</summary>
    /// <remarks>
    /// Different lengths as well as different colours, because the check this
    /// exists for is usually made in peripheral vision or on a screenshot, and
    /// "which of these three identical sticks is the green one" is a much worse
    /// question than "which is longest". X red long, Y green medium, Z blue
    /// short, as the project plan §5.2 specifies.
    /// </remarks>
    private static bool EnsureTriad(Transform parent, Scene scene)
    {
        if (parent.Find(TriadName) != null) return false;

        var triad = new GameObject(TriadName);
        SceneManager.MoveGameObjectToScene(triad, scene);
        triad.transform.SetParent(parent, false);

        var axes = new (Vector3 dir, Color colour, float length, string name)[]
        {
            (Vector3.right,   Color.red,   0.30f, "X_red_long"),
            (Vector3.up,      Color.green, 0.20f, "Y_green_medium"),
            (Vector3.forward, Color.blue,  0.10f, "Z_blue_short"),
        };
        foreach (var axis in axes)
        {
            var bar = GameObject.CreatePrimitive(PrimitiveType.Cube);
            SceneManager.MoveGameObjectToScene(bar, scene);
            bar.name = axis.name;
            bar.transform.SetParent(triad.transform, false);
            bar.transform.localScale =
                axis.dir * axis.length + (Vector3.one - axis.dir) * 0.01f;
            bar.transform.localPosition = axis.dir * (axis.length * 0.5f);
            // Colliders on a debug marker are pure cost: nothing in this app uses
            // Unity physics, and MuJoCo decides every contact there is.
            UnityEngine.Object.DestroyImmediate(bar.GetComponent<Collider>());
            var mat = new Material(Shader.Find("Universal Render Pipeline/Unlit"))
            {
                color = axis.colour,
            };
            bar.GetComponent<MeshRenderer>().sharedMaterial = mat;
        }
        Log("created the axis triad (X red long, Y green medium, Z blue short)");
        return true;
    }

    /// <summary>One placeholder cube per manifest body, so something moves.</summary>
    /// <remarks>
    /// Placeholders, not the real meshes, and that is Stage 3's whole point:
    /// prove the wire and the coordinates first. The L20's 22 visual meshes are
    /// **377,724 triangles** against a Quest 3 whole-frame budget of ~250-500k,
    /// so importing them before the axes are confirmed means debugging the
    /// transport and the render budget at the same time. Stage 4 replaces these
    /// — and can, because the object names come from the manifest either way.
    /// </remarks>
    private static bool EnsureBodyPlaceholders(TextAsset manifest, Transform parent,
                                               Scene scene)
    {
        var changed = false;
        // Deliberately not a JSON library: the editor assembly should not gain a
        // dependency to read one field, and the shape is fixed by
        // sim/vr_link.py's SceneManifest.
        foreach (Match m in Regex.Matches(manifest.text,
                                          "\"unity_object\"\\s*:\\s*\"([^\"]+)\""))
        {
            string name = m.Groups[1].Value;
            if (parent.Find(name) != null) continue;
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            SceneManager.MoveGameObjectToScene(go, scene);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localScale = Vector3.one * 0.05f;
            UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
            Log($"created placeholder '{name}'");
            changed = true;
        }
        return changed;
    }

    private const string MeshDir = "Assets/L20Meshes";

    /// <summary>Put the real L20 meshes on the body objects, replacing the cubes.</summary>
    /// <remarks>
    /// Built here from a plain float/int blob rather than imported as a model,
    /// and that is the point. Unity's model importer applies its own
    /// right-to-left-handed conversion, and the failure mode when it disagrees
    /// with ours is a hand that is *subtly mirrored* — visually plausible, and
    /// not noticed until a thumb opposes the wrong way. The same class of bug
    /// as the tracking basis, which cost a session.
    ///
    /// So `sim/export_l20_meshes.py` converts the vertices next to the
    /// transform that is already tested, bakes in each geom's local offset,
    /// reverses the winding for the handedness flip, and writes them raw.
    /// Nothing here interprets a convention; it copies numbers into a Mesh.
    /// </remarks>
    private static bool ApplyL20Meshes(Transform parent)
    {
        var indexPath = $"{MeshDir}/l20_meshes.json";
        var index = AssetDatabase.LoadAssetAtPath<TextAsset>(indexPath);
        if (index == null)
        {
            Log($"no {indexPath}; bodies keep their placeholder cubes. Generate it "
              + "with `python3 sim/export_l20_meshes.py --out <project>/Assets/L20Meshes`");
            return false;
        }

        var changed = false;
        Newtonsoft.Json.Linq.JObject root;
        try
        {
            root = Newtonsoft.Json.Linq.JObject.Parse(index.text);
        }
        catch (Exception ex)
        {
            Log($"WARNING: {indexPath} will not parse: {ex.Message}");
            return false;
        }

        // --- the hand's links, onto the objects the manifest already made ----
        foreach (var entry in root["meshes"] ?? new Newtonsoft.Json.Linq.JArray())
        {
            var objectName = (string)entry["unity_object"];
            var fileName = (string)entry["file"];
            var target = parent.Find(objectName);
            if (target == null)
            {
                Log($"WARNING: {objectName} named by the mesh index is not in the scene");
                continue;
            }
            var mesh = LoadOrBuildMesh(fileName, objectName, ref changed);
            if (mesh == null) continue;

            var filter = target.GetComponent<MeshFilter>();
            if (filter == null) filter = target.gameObject.AddComponent<MeshFilter>();
            if (filter.sharedMesh != mesh)
            {
                filter.sharedMesh = mesh;
                // The placeholder was a 5 cm cube; the mesh is already in metres.
                target.localScale = Vector3.one;
                changed = true;
            }
        }

        // --- the world: table, floor, target zone ----------------------------
        // These are geoms on MuJoCo's *worldbody*, not bodies, which is why the
        // first version of the downlink left them out and the operator got a
        // hand floating in the void with nothing to rest on. They never move,
        // so they are built once here instead of costing wire every frame.
        foreach (var entry in root["statics"] ?? new Newtonsoft.Json.Linq.JArray())
        {
            var objectName = (string)entry["unity_object"];
            var fileName = (string)entry["file"];
            var mesh = LoadOrBuildMesh(fileName, objectName, ref changed);
            if (mesh == null) continue;

            var target = parent.Find(objectName);
            if (target == null)
            {
                var go = new GameObject(objectName);
                SceneManager.MoveGameObjectToScene(go, parent.gameObject.scene);
                go.transform.SetParent(parent, false);
                target = go.transform;
                Log($"created {objectName}");
                changed = true;
            }
            var filter = target.GetComponent<MeshFilter>();
            if (filter == null) filter = target.gameObject.AddComponent<MeshFilter>();
            filter.sharedMesh = mesh;

            var renderer = target.GetComponent<MeshRenderer>();
            if (renderer == null) renderer = target.gameObject.AddComponent<MeshRenderer>();
            var rgba = entry["rgba"];
            var colour = rgba == null
                ? Color.grey
                : new Color((float)rgba[0], (float)rgba[1], (float)rgba[2],
                            (float)rgba[3]);
            renderer.sharedMaterial = StaticMaterial(objectName, colour);
        }

        if (changed)
        {
            AssetDatabase.SaveAssets();
            Log("applied the L20 meshes and the world geometry");
        }
        return changed;
    }

    private static Mesh LoadOrBuildMesh(string fileName, string label, ref bool changed)
    {
        var assetPath = $"{MeshDir}/{Path.GetFileNameWithoutExtension(fileName)}.asset";
        var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(assetPath);
        if (mesh != null) return mesh;

        var blob = AssetDatabase.LoadAssetAtPath<TextAsset>($"{MeshDir}/{fileName}");
        if (blob == null)
        {
            Log($"WARNING: missing blob {MeshDir}/{fileName}");
            return null;
        }
        mesh = BuildMesh(blob, label);
        if (mesh == null) return null;
        AssetDatabase.CreateAsset(mesh, assetPath);
        changed = true;
        return mesh;
    }

    /// <summary>A URP Lit material in the geom's own colour, transparent if it is.</summary>
    private static Material StaticMaterial(string name, Color colour)
    {
        var path = $"{MeshDir}/{name}_mat.mat";
        var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (mat == null)
        {
            mat = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            AssetDatabase.CreateAsset(mat, path);
        }
        mat.color = colour;
        if (colour.a < 0.999f)
        {
            // The target zone is a translucent pad. URP will not honour alpha
            // until the surface type is switched — left opaque it becomes a
            // solid green disc the object cannot be seen resting on.
            mat.SetFloat("_Surface", 1f);                  // 1 = Transparent
            mat.SetFloat("_Blend", 0f);                    // alpha blend
            mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            mat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            mat.SetInt("_ZWrite", 0);
        }
        EditorUtility.SetDirty(mat);
        return mat;
    }

    /// <summary>``magic|version|nvert|ntri|f32 verts|f32 normals|i32 tris``, LE.</summary>
    private static Mesh BuildMesh(TextAsset blob, string label)
    {
        var bytes = blob.bytes;
        if (bytes.Length < 16 || bytes[0] != 'L' || bytes[1] != '2'
            || bytes[2] != '0' || bytes[3] != 'M')
        {
            Log($"WARNING: {label}: not an L20M blob");
            return null;
        }
        int version = BitConverter.ToInt32(bytes, 4);
        int nvert = BitConverter.ToInt32(bytes, 8);
        int ntri = BitConverter.ToInt32(bytes, 12);
        if (version != 2)
        {
            Log($"WARNING: {label}: blob version {version}, this build reads 2. "
              + "Re-run sim/export_l20_meshes.py.");
            return null;
        }

        var verts = new Vector3[nvert];
        int o = 16;
        for (int i = 0; i < nvert; i++, o += 12)
        {
            verts[i] = new Vector3(BitConverter.ToSingle(bytes, o),
                                   BitConverter.ToSingle(bytes, o + 4),
                                   BitConverter.ToSingle(bytes, o + 8));
        }
        var normals = new Vector3[nvert];
        for (int i = 0; i < nvert; i++, o += 12)
        {
            normals[i] = new Vector3(BitConverter.ToSingle(bytes, o),
                                     BitConverter.ToSingle(bytes, o + 4),
                                     BitConverter.ToSingle(bytes, o + 8));
        }
        var tris = new int[ntri * 3];
        for (int i = 0; i < tris.Length; i++, o += 4) tris[i] = BitConverter.ToInt32(bytes, o);

        var mesh = new Mesh { name = label };
        // 16-bit indices top out at 65,535 vertices. The palm is close enough
        // to that at a tighter tolerance that a budget change should not
        // silently truncate it into confetti.
        if (nvert > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
        mesh.SetVertices(verts);
        mesh.SetTriangles(tris, 0);
        // NOT RecalculateNormals. Unity's has no crease angle — it smooths
        // everything, and a machined part with flat faces and hard edges then
        // reads as melted plastic. The exporter splits vertices at creases and
        // ships the normals; recalculating here would throw that away and undo
        // half of what makes the hand look like a hand.
        mesh.SetNormals(normals);
        mesh.RecalculateBounds();
        Log($"built mesh {label}: {nvert:N0} verts, {ntri:N0} tris");
        return mesh;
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

    /// <summary>Everything, for a single headless invocation.</summary>
    /// <remarks>
    /// WireVrScene sits between the two because the downlink objects have to be
    /// in the saved scene before the player is built — a build picks up
    /// Scene.unity as it is on disk, so wiring after it would ship an APK that
    /// compiles the receiver and has nothing for it to move.
    /// </remarks>
    public static void WireAndBuild()
    {
        PurgeCloudDuplicates();
        WireScene();
        WireVrScene();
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
