using UnityEngine;
using TMPro; 
using UnityEngine.UI;
using System;
using System.Net.Sockets;

public class AppManager : MonoBehaviour
{
    public static AppManager Instance { get; private set; } 

    [Header("UI References")]
    public TMP_Dropdown protocolDropdown; 
    public TMP_InputField ipInputField;
    public TMP_InputField portInputField;
    public TMP_Dropdown handDropdown;     
    public GameObject menuPanel;          
    
    [Header("Network Status References")]
    public TextMeshProUGUI networkStatusText; 
    public Button btnStart;                

    [Header("Build Info")]
    public TextMeshProUGUI versionText;   

    [Header("Visual Settings")]
    public Toggle visualizationToggle; 
    public bool ShowLandmarks => visualizationToggle != null && visualizationToggle.isOn;

    [Header("Debug and Experimental")]
    public Toggle debugInfoToggle;
    public bool ShowDebugInfo => debugInfoToggle != null && debugInfoToggle.isOn;

    public Toggle videoStreamToggle;
    public bool ShowVideoStream => videoStreamToggle != null && videoStreamToggle.isOn;

    public Toggle headPoseToggle;
    public bool TrackHeadPose => headPoseToggle != null && headPoseToggle.isOn;

    [Tooltip("Stream passthrough camera frames on port 8001 (Quest 3/3S only).")]
    public Toggle passthroughToggle;

    [Tooltip("Used when no Camera toggle is wired into the menu. The PC can " +
             "still turn the camera on and off over the control channel.")]
    public bool passthroughDefault = true;

    /// <summary>Whether to stream passthrough frames.</summary>
    /// <remarks>
    /// Falls back to <see cref="passthroughDefault"/> when no toggle is
    /// assigned, rather than to <c>false</c>. Deliberate: adding the Camera
    /// toggle to the menu is the one part of the scene setup that cannot be
    /// scripted, and defaulting to "off" would mean the camera silently never
    /// starts on a build where someone skipped that step — which looks
    /// identical to a broken camera. The PC control channel can still toggle
    /// it either way (`!cmd video on|off`).
    /// </remarks>
    public bool StreamPassthrough =>
        passthroughToggle != null ? passthroughToggle.isOn : passthroughDefault;

    [Header("Interaction Settings")]
    public GameObject[] rayInteractors;

    [Header("Hand Visuals")]
    public GameObject syntheticHandLeft;
    public GameObject syntheticHandRight;

    [Header("Logging Settings")]
    public string targetLogSource = "Left"; 

    [Header("Automation")]
    [Tooltip("Begin streaming as soon as the app can reach the recorder, with " +
             "no Start press. Retries until the recorder is listening.")]
    public bool autoStartStreaming = true;

    [Tooltip("Seconds between auto-start attempts while the recorder is absent.")]
    public float autoStartRetryS = 3.0f;

    [Header("Status")]
    public bool isStreaming = false;
    private string _connectionErrorMessage = ""; 
    private Color _statusColor = Color.green; // Persistent color cache

    public string ServerIP { get; private set; }
    public int ServerPort { get; private set; }
    public int SelectedProtocol { get; private set; } 
    public int SelectedHandMode { get; private set; } 

    private void Awake()
    {
        if (Instance != null && Instance != this) Destroy(this);
        else Instance = this;
    }

    private void Start()
    {
        // Automatically pulls from Project Settings > Player > Version
        string version = Application.version; 
        
        if (versionText != null) 
        {
            versionText.text = $"v{version}";
        }

        if (protocolDropdown != null)
        {
            protocolDropdown.onValueChanged.AddListener(OnProtocolChanged);
            // OnProtocolChanged(protocolDropdown.value);
        }

        ipInputField.onValueChanged.AddListener(delegate { ClearError(); });
        portInputField.onValueChanged.AddListener(delegate { ClearError(); });
        // Load saved config (if any)
        LoadConfig();
        ApplyVideoCanvasVisibility();
    }

    private void SaveConfig()
    {
        // Save the current UI values to disk
        PlayerPrefs.SetInt("SavedProtocol", protocolDropdown.value);
        PlayerPrefs.SetString("SavedIP", ipInputField.text);
        PlayerPrefs.SetString("SavedPort", portInputField.text);
        PlayerPrefs.SetInt("SavedHandMode", handDropdown.value);

        // The toggles. Saved here AND on every change (see WireToggle) so a
        // setting survives a session the operator abandoned before pressing
        // Start — previously they reset to their scene defaults every launch,
        // which meant re-ticking Head pose every single time.
        SaveToggle("SavedShowLandmarks", visualizationToggle);
        SaveToggle("SavedShowDebug", debugInfoToggle);
        SaveToggle("SavedVideoStream", videoStreamToggle);
        SaveToggle("SavedHeadPose", headPoseToggle);
        SaveToggle("SavedPassthrough", passthroughToggle);

        // Force write to disk immediately
        PlayerPrefs.Save();
        Debug.Log("[AppManager] Config Saved.");
    }

    private static void SaveToggle(string key, Toggle toggle)
    {
        if (toggle != null) PlayerPrefs.SetInt(key, toggle.isOn ? 1 : 0);
    }

    private static void LoadToggle(string key, Toggle toggle, bool fallback)
    {
        if (toggle == null) return;
        toggle.isOn = PlayerPrefs.HasKey(key) ? PlayerPrefs.GetInt(key) == 1 : fallback;
    }

    private void WireToggle(Toggle toggle)
    {
        if (toggle == null) return;
        toggle.onValueChanged.AddListener(delegate { SaveConfig(); });
    }

    private void LoadConfig()
    {
        // 1. Load Protocol (Default to 2: TCP Wireless if not found)
        if (PlayerPrefs.HasKey("SavedProtocol"))
        {
            int savedProto = PlayerPrefs.GetInt("SavedProtocol");
            // This triggers OnProtocolChanged, which sets default IPs
            protocolDropdown.value = savedProto; 
        }

        // 2. Load IP (Overwrite the default set by the dropdown)
        if (PlayerPrefs.HasKey("SavedIP"))
        {
            ipInputField.text = PlayerPrefs.GetString("SavedIP");
        }

        // 3. Load Port
        if (PlayerPrefs.HasKey("SavedPort"))
        {
            portInputField.text = PlayerPrefs.GetString("SavedPort");
        }

        // 4. Load Hand Mode
        if (PlayerPrefs.HasKey("SavedHandMode"))
        {
            handDropdown.value = PlayerPrefs.GetInt("SavedHandMode");
        }

        // 5. Toggles. Head pose defaults ON because a recording made without it
        //    cannot be re-expressed in head coordinates afterwards, and that is
        //    not recoverable. Debug defaults OFF — it now only drives the HUD;
        //    the `t=` timestamp it used to gate is sent unconditionally.
        LoadToggle("SavedShowLandmarks", visualizationToggle, true);
        LoadToggle("SavedShowDebug", debugInfoToggle, false);
        LoadToggle("SavedVideoStream", videoStreamToggle, false);
        LoadToggle("SavedHeadPose", headPoseToggle, true);
        LoadToggle("SavedPassthrough", passthroughToggle, true);

        // Persist on change, not only when Start is pressed: a toggle flipped
        // and then left alone is still the operator's intent for next time.
        WireToggle(visualizationToggle);
        WireToggle(debugInfoToggle);
        WireToggle(videoStreamToggle);
        WireToggle(headPoseToggle);
        WireToggle(passthroughToggle);
    }

    // --- remote control (docs/quest-app-protocol.md §3) -------------------
    // The PC's equivalents of reaching into the menu. Setting the toggle rather
    // than a private field is deliberate: it fires WireToggle -> SaveConfig, so
    // a remotely-set option is remembered exactly like a hand-set one, and the
    // in-VR menu shows the truth.
    public void SetPassthrough(bool on)
    {
        // Works with or without the menu toggle — see StreamPassthrough.
        passthroughDefault = on;
        if (passthroughToggle != null) passthroughToggle.isOn = on;
        else PlayerPrefs.SetInt("SavedPassthrough", on ? 1 : 0);
    }

    public void SetHeadPose(bool on)
    {
        if (headPoseToggle != null) headPoseToggle.isOn = on;
    }

    public void SetHandMode(string mode)
    {
        if (handDropdown == null) return;
        int index;
        switch (mode.ToLowerInvariant())
        {
            case "both":  index = 0; break;
            case "left":  index = 1; break;
            case "right": index = 2; break;
            default:      index = handDropdown.value; break;
        }
        handDropdown.value = index;
        SelectedHandMode = index;
        SaveConfig();
    }

    private void Update()
    {
        // If streaming, check if the user clicks the Left Menu Button
        // This is the flat button with three lines on the Left Quest Controller
        if (isStreaming && OVRInput.GetDown(OVRInput.Button.Start, OVRInput.Controller.LTouch))
        {
            StopStreaming(); 
        }

        if (!isStreaming)
        {
            ValidateNetwork();
            TryAutoStart();
        }
    }

    // -----------------------------------------------------------------------
    // auto-start
    // -----------------------------------------------------------------------
    /// <summary>Start streaming without a Start press, and keep trying.</summary>
    /// <remarks>
    /// A retry loop rather than a single attempt at launch, because the app is
    /// usually running before the recorder is: the headset is put on, and only
    /// then does someone reach for the laptop. One attempt would simply fail.
    ///
    /// It deliberately does NOT restart after <see cref="StopStreaming"/>. That
    /// is the wearer pressing Stop, and an auto-start that immediately undoes it
    /// makes the Stop button useless — the only way out would be to quit the
    /// app. A disconnection is different: nobody asked for that, so
    /// HandleDisconnection leaves auto-start armed and the link comes back on
    /// its own when the recorder returns.
    /// </remarks>
    private void TryAutoStart()
    {
        if (!autoStartStreaming || _userStopped) return;
        if (Time.unscaledTime < _nextAutoStartAt) return;
        _nextAutoStartAt = Time.unscaledTime + Mathf.Max(0.5f, autoStartRetryS);
        OnStartStreaming();
    }

    private bool _userStopped;
    private float _nextAutoStartAt;
    
    private void OnDestroy()
    {
        if (protocolDropdown != null)
        {
            protocolDropdown.onValueChanged.RemoveListener(OnProtocolChanged);
        }
    }

private void OnProtocolChanged(int index)
    {
        ClearError();
        if (index == 0) // UDP
        {
            if (ipInputField != null) ipInputField.text = "255.255.255.255";
            if (portInputField != null) portInputField.text = "9000";
            UpdateStatusUI("UDP Ready", Color.green, true);
        }
        else if (index == 1) // TCP (Wired / ADB)
        {
            if (ipInputField != null) ipInputField.text = "127.0.0.1";
            if (portInputField != null) portInputField.text = "8000"; 
            StartCoroutine(QuickTCPCheck());
        }
        else if (index == 2) // TCP (Wireless) - NEW
        {
            // Set a placeholder or the last known IP. 
            if (ipInputField != null) ipInputField.text = "192.168.1.1"; // Placeholder for the PC's Wi-Fi IP
            if (portInputField != null) portInputField.text = "8000"; 
            StartCoroutine(QuickTCPCheck());
        }
    }

    public void ClearError()
    {
        _connectionErrorMessage = "";
        _statusColor = Color.green;
    }

    private void ValidateNetwork()
    {
        if (Application.internetReachability == NetworkReachability.NotReachable)
        {
            UpdateStatusUI("Error: No Active Network Connection", Color.red, false);
            return;
        }

        if (!string.IsNullOrEmpty(_connectionErrorMessage))
        {
            // Uses the persistent color (Red or Yellow) set by the connection logic
            UpdateStatusUI(_connectionErrorMessage, _statusColor, true);
            return;
        }

        UpdateStatusUI("System Ready", Color.green, true);
    }

    private void UpdateStatusUI(string message, Color color, bool canStart)
    {
        _statusColor = color; // Cache the color for the Update loop
        if (networkStatusText != null)
        {
            networkStatusText.text = message;
            networkStatusText.color = color;
        }

        if (btnStart != null)
        {
            btnStart.interactable = canStart;
            var breather = btnStart.GetComponent<UIButtonBreather>();
            if (breather != null) breather.enabled = canStart;
        }
    }

    public async void OnStartStreaming()
    {
        _userStopped = false;          // a manual Start re-arms auto-start
        ClearError();
        ServerIP = ipInputField.text;
        
        int parsedPort;
        if (!int.TryParse(portInputField.text, out parsedPort))
        {
            UpdateStatusUI("Error: Port number is invalid", Color.red, false);
            return;
        }
        ServerPort = parsedPort;

        SelectedProtocol = protocolDropdown.value;
        SelectedHandMode = handDropdown.value;

        // --- UPDATED TCP CHECK BLOCK ---
        if (SelectedProtocol == 1 || SelectedProtocol == 2) // TCP wireless and wired
        {
            try 
            {
                // Optional: visual feedback that we are trying
                UpdateStatusUI($"Connecting to {ServerIP}...", Color.yellow, false);

                using (TcpClient testClient = new TcpClient())
                {
                    IAsyncResult result = testClient.BeginConnect(ServerIP, ServerPort, null, null);
                    
                    // Wait for 1 second max
                    bool success = result.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(1));
                    
                    if (!success)
                    {
                        // Clean up manually if we timed out
                        try { testClient.Close(); } catch {}
                        throw new Exception("Connection Timed Out");
                    }

                    // CRITICAL: EndConnect throws the specific SocketException (Refused/Unreachable)
                    testClient.EndConnect(result);
                }
            }
            catch (Exception ex)
            {
                // 1. Get the real error message (e.g. "No connection could be made...", "Timed Out")
                string realError = ex.Message;
                
                // 2. Format a shorter message for the small UI text
                _connectionErrorMessage = $"TCP Connection Error: {realError}";
                
                // 3. LOG EVERYTHING to the HUD/Console
                // This will show up on your shared screen log
                string detailedLog = $"TCP Connection Target: {ServerIP}:{ServerPort}\nException: {realError}";
                SendLog(detailedLog);
                Debug.LogError(detailedLog); // Also print to ADB Logcat

                UpdateStatusUI(_connectionErrorMessage, Color.red, true);
                return; 
            }
        }
        // -------------------------------

        UpdateStatusUI("Streaming Active", Color.green, true);

        // Save the current config for next time
        SaveConfig();
        
        string protocolName = protocolDropdown.options[SelectedProtocol].text;
        string handName = handDropdown.options[SelectedHandMode].text;
        string statusMsg = $"Stream started! \nIP: {ServerIP} \nPort: {ServerPort} \nProtocol: {protocolName} \nHands: {handName}";
        SendLog(statusMsg);
        
        if(menuPanel != null) menuPanel.SetActive(false);

        ToggleRays(false);
        UpdateHandVisuals(SelectedHandMode);
        isStreaming = true;

        // Optional host->Quest video plane (separate from telemetry transport).
        //
        // Its failures are reported and then dropped, and that is the whole
        // point: this plane is a convenience, the hand stream is the product.
        // Tearing the session down when it fails cost a debugging session —
        // a host running the teleop script serves telemetry on 8000 but has no
        // signaling server on 8765, so every auto-start got as far as sending
        // real frames, failed here, called HandleDisconnection, and was retried
        // 3 s later by TryAutoStart. From the PC that looked like a headset
        // streaming in ~1 s bursts at 2 Hz with sockets piling up, and nothing
        // anywhere said "video". An optional feature must not be able to do
        // that to a required one.
        if (ShowVideoStream)
        {
            string videoError = null;
            if (string.Equals(ServerIP, "255.255.255.255", StringComparison.Ordinal))
            {
                videoError = "video needs a concrete host IP, not broadcast";
            }
            else
            {
                VideoStreamManager manager = FindFirstObjectByType<VideoStreamManager>();
                if (manager == null)
                {
                    videoError = "video manager missing from scene";
                }
                else
                {
                    try
                    {
                        bool ok = await manager.StartVideoSession(
                            ServerIP,
                            8765,
                            "720p30",
                            false
                        );
                        if (!ok) videoError = "video session failed to start";
                    }
                    catch (Exception ex)
                    {
                        videoError = $"video session error: {ex.Message}";
                    }
                }
            }

            if (videoError != null)
            {
                // Say it once, on the HUD and in logcat, and keep streaming.
                Debug.LogWarning($"[Video] {videoError}; telemetry continues.");
                SendLog($"Video off: {videoError}.\nHand streaming is unaffected.");
                HideVideoCanvas();
            }
        }
        else
        {
            ApplyVideoCanvasVisibility();
        }
    }

    // Called by the Streamer when the socket dies
    public void HandleDisconnection(string errorMsg)
    {
        // Prevent spamming if multiple hands fail at once
        if (!isStreaming) return;

        Debug.LogError($"[Network] TCP Disconnect Triggered: {errorMsg}");
        
        // 1. Reset Logic
        isStreaming = false;
        
        // 2. Re-enable UI
        if (menuPanel != null) 
        {
            menuPanel.SetActive(true);
            
            // Optional: Recenter menu in front of user so they see the error
            MenuRecenter recenter = FindFirstObjectByType<MenuRecenter>();
            if (recenter != null) recenter.Recenter();
        }
        ToggleRays(true);

        // 3. Show Error Status
        _connectionErrorMessage = $"TCP Disconnected: {errorMsg}"; // persistent
        UpdateStatusUI(_connectionErrorMessage, Color.yellow, true);
        SendLog($"Connection dropped: {errorMsg}");
        StopVideoSessionAsync("disconnection");
        ApplyVideoCanvasVisibility();
    }

    public void StopStreaming()
    {
        _userStopped = true;           // the wearer asked; do not undo it
        isStreaming = false;
        ClearError();
        StopVideoSessionAsync("user_stop");
        ApplyVideoCanvasVisibility();

        // Re-enable UI and Rays for interaction
        if (menuPanel != null) 
        {
            menuPanel.SetActive(true);
            MenuRecenter recenterScript = FindFirstObjectByType<MenuRecenter>();
            if (recenterScript != null) recenterScript.Recenter();
        }
        ToggleRays(true);

        SendLog("Streaming stopped by user.");
    }

    private async void StopVideoSessionAsync(string reason)
    {
        VideoStreamManager manager = FindFirstObjectByType<VideoStreamManager>();
        if (manager != null)
        {
            try
            {
                await manager.StopVideoSession(reason);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Video] Stop failed: {ex.Message}");
            }
        }
    }

    private void UpdateHandVisuals(int mode)
    {
        bool showLeft = (mode == 0 || mode == 1);
        bool showRight = (mode == 0 || mode == 2);

        if (syntheticHandLeft != null) syntheticHandLeft.SetActive(showLeft);
        if (syntheticHandRight != null) syntheticHandRight.SetActive(showRight);
    }

    private void ToggleRays(bool state)
    {
        if (rayInteractors == null) return;
        foreach (var ray in rayInteractors)
        {
            if (ray != null) ray.SetActive(state);
        }
    }

    private void SendLog(string message)
    {
        if (LogManager.Instance != null)
            LogManager.Instance.Log(targetLogSource, message);
        else
            Debug.Log($"[{targetLogSource}] {message}");
    }

    private void ApplyVideoCanvasVisibility()
    {
        VideoStreamManager manager = FindFirstObjectByType<VideoStreamManager>();
        if (manager == null)
        {
            return;
        }
        manager.SetVideoUiVisible(isStreaming && ShowVideoStream);
    }

    /// <summary>Hide the video plane whatever the toggle says.</summary>
    /// <remarks>
    /// The counterpart of <see cref="ApplyVideoCanvasVisibility"/>, for the one
    /// case that method gets wrong: a video session that failed. The toggle is
    /// still on, so honouring it would put the failed panel back in front of the
    /// wearer and leave it there for the rest of the session.
    /// </remarks>
    private void HideVideoCanvas()
    {
        VideoStreamManager manager = FindFirstObjectByType<VideoStreamManager>();
        if (manager != null) manager.SetVideoUiVisible(false);
    }

    private System.Collections.IEnumerator QuickTCPCheck()
    {
        UpdateStatusUI("Checking TCP Connection...", Color.yellow, false);
        
        string targetIP = ipInputField.text;
        int targetPort;
        if (!int.TryParse(portInputField.text, out targetPort)) yield break;

        bool success = false;
        
        var task = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                using (TcpClient client = new TcpClient())
                {
                    var result = client.BeginConnect(targetIP, targetPort, null, null);
                    if (result.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
                    {
                        client.EndConnect(result);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        });

        while (!task.IsCompleted) yield return null;
        success = task.Result;

        if (!success)
        {
            _connectionErrorMessage = "TCP Error: Connection refused. Is host server running?";
            // Persistent Yellow for the passive background check
            UpdateStatusUI(_connectionErrorMessage, Color.yellow, true);
        }
    }
}
