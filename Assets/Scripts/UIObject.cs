using TMPro;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;
using UnityEngine.UI;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Numerics;
using System.Collections;


public class Menu : MonoBehaviour
{
    // Join UI state
    private bool showingJoin = false;
    private bool showCalendar = false;
    private bool showStatus = false;
    private string ip = "127.0.0.1";
    private string port = "52733";
    private string status = "";
    private string logText = "";
    private DateTime selectedDate = DateTime.Now.Date;
    private TimeSpan selectedTime = DateTime.Now.TimeOfDay;

    private ServerUDPObject _server;
    readonly ConcurrentQueue<string> log = new();
    private bool isStartingServer = false;
    private bool isHosting = false;
    private float serverStartT0 = 0f;
    private Coroutine startTimerCo;

    public ClientUDP? clientUdp;
    void Update()
    {
        // drain log
        if (log.Count > 0)
        {
            while (log.TryDequeue(out var s))
            {
                logText += s + "\n";
            }
        }
    }

    void OnGUI()
    {
        GUILayout.BeginArea(new Rect(30, 20, 360, 260), GUI.skin.box);
        GUILayout.BeginVertical();
        if (showStatus)
        {
            GUILayout.Label("Status: " + status);
            GUILayout.Space(6);
            GUILayout.BeginVertical(GUI.skin.box);
            GUILayout.Label("Log:");
            GUILayout.Label(logText);
            GUILayout.Space(6);
            if (GUILayout.Button("Close", GUILayout.Height(28)))
            {
                showStatus = false;
                showingJoin = false;
                status = "";
            }
            GUILayout.EndVertical();

            GUILayout.EndVertical();
            GUILayout.EndArea();
            return;
        }
        else if (showCalendar)
        {
            // Calendar flow: Date + Time + Start + Back
            GUILayout.Label("Select Date:");
            string dateStr = GUILayout.TextField(selectedDate.ToString("yyyy-MM-dd"));
            if (DateTime.TryParseExact(dateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                selectedDate = dt;
            }

            GUILayout.Label("Select Time:");
            string timeStr = GUILayout.TextField(selectedTime.ToString(@"hh\:mm"));
            if (TimeSpan.TryParseExact(timeStr, @"hh\:mm", CultureInfo.InvariantCulture, out var ts))
            {
                selectedTime = ts;
            }

            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Start", GUILayout.Height(28)))
            {
                DateTime combined = selectedDate.Date + selectedTime;
                status = $"Setting simulation at date {combined}…";
                showCalendar = false;
                showStatus = true;
                TryStartHost();
            }
            if (GUILayout.Button("Back", GUILayout.Height(28)))
            {
                showCalendar = false;
                showingJoin = false;
                status = "";
            }
            GUILayout.EndHorizontal();
        }
        else if (showingJoin)
        {
            // Join flow: IP + Port + Connect + Back
            GUILayout.Label("Server IP:");
            ip = GUILayout.TextField(ip);

            GUILayout.Label("Server Port:");
            port = GUILayout.TextField(port);

            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Connect", GUILayout.Height(28)))
            {
                TryJoin(ip, port);
            }
            if (GUILayout.Button("Back", GUILayout.Height(28)))
            {
                showingJoin = false;
                showCalendar = false;
                status = "";
            }
            GUILayout.EndHorizontal();
        }
        else
        {
            // Default screen: Host / Join
            if (GUILayout.Button("Host", GUILayout.Height(32)))
            {
                showCalendar = true;
            }

            if (GUILayout.Button("Join", GUILayout.Height(32)))
            {
                showingJoin = true;
                status = "";
            }
        }

        if (!string.IsNullOrEmpty(status))
        {
            GUILayout.Space(8);
            GUILayout.Label(status);
        }

        GUILayout.Space(8);
        if (GUILayout.Button("Quit"))
        {
            UnityEditor.EditorApplication.isPlaying = false;
            Application.Quit();
        }

        GUILayout.EndVertical();
        GUILayout.EndArea();
    }

    private async void TryStartHost()
    {
        Application.runInBackground = true; // keep server alive when window is not focused

        if (_server == null)
        {
            _server = new ServerUDPObject();
            // marshal server events onto main thread if needed
            _server.Started += () =>
            {
                isHosting = true; status = $"Hosting UDP on {_server.LocalIp}:{_server.Port}";
                _server.ClientJoined += (id, ep) => { logText += $"Client {id} joined from {ep}\n"; };
                _server.ClientLeft += (id, ep) => { logText += $"Client {id} left\n"; };
            };
            _server.Stopped += () => { isHosting = false; status = "Server stopped."; };
            _server.StartFailed += (ex) => { isHosting = false; status = "Server failed: " + ex.Message; };
        }

        isStartingServer = true;
        serverStartT0 = Time.realtimeSinceStartup;

        if (startTimerCo != null) StopCoroutine(startTimerCo);
        startTimerCo = StartCoroutine(StartTimerUI());

        bool ok = await _server.StartAsync(52733);

        isStartingServer = false;               // stop the timer
        if (startTimerCo != null) { StopCoroutine(startTimerCo); startTimerCo = null; }

        if (ok && _server.IsRunning)
        {
            status = $"Hosting UDP on IP {_server.LocalIp}\nPort {_server.Port}";
            TryJoin(_server.LocalIp, _server.Port.ToString(), is_host: true);
        }
        else
        {
            status = "Failed to start server.";
        }
    }

    private async void TryJoin(string ip, string port, bool is_host = false)
    {
        if (!ushort.TryParse(port, out var p))
        {
            status = "Invalid port.";
            return;
        }

        status = is_host ? "Joining as host client…" : $"Joining {ip}:{p}…";
        showingJoin = true;

        clientUdp = clientUdp ?? FindObjectOfType<ClientUDP>() ?? gameObject.AddComponent<ClientUDP>();

        bool ok = await clientUdp.StartClient(ip, p, timeoutMs: 5000);
        if (ok)
        {
            status = $"Joined as ID={clientUdp.ownId}";
            showingJoin = false;
        }
        else
        {
            status = "Join timed out or failed.";
        }
    }

    void OnApplicationQuit() { if (_server != null) _ = _server.StopAsync(); }
    void OnDestroy()
    {
        if (_server != null) _ = _server.StopAsync();
        if (startTimerCo != null) StopCoroutine(startTimerCo);
    }

    private async void TryStopHost()
    {
        if (_server != null) await _server.StopAsync();
    }

    private IEnumerator StartTimerUI()
    {
        string[] spin = { "⠋", "⠙", "⠚", "⠞", "⠖", "⠦", "⠴", "⠲", "⠳", "⠓" };
        int i = 0;

        while (isStartingServer)
        {
            float elapsed = Time.realtimeSinceStartup - serverStartT0;
            status = $"{spin[i % spin.Length]} Starting server… {elapsed:F1}s";
            i++;

            // timeout
            if (elapsed >= 20)
            {
                isStartingServer = false;
                status = "Start timed out.";
                if (_server != null) _ = _server.StopAsync(); // fire-and-forget cleanup
                yield break;
            }

            yield return new WaitForSeconds(0.1f);
        }
    }
}


