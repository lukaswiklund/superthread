using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Superthread.Parallel;
using Superthread.Pathfinding;
using Superthread.Rendering;
using ColossalFramework;
using ColossalFramework.UI;
using UnityEngine;

namespace Superthread.UI
{
    // Lives for the loaded city: re-checks other mods' patches now and then, runs the A/B benchmark and
    // draws the stats window (Ctrl+Alt+P).
    internal sealed class Overlay : MonoBehaviour
    {
        private const float PolicyInterval = 10f;
        private const float BenchWarmup = 10f;
        private const float BenchWindow = 20f;
        private const int BenchRounds = 3;
        private const string BenchArgument = "-superthread-bench";
        private const string ProfileArgument = "-superthread-profile";

        private static GameObject s_host;

        private bool _visible;
        private Rect _window = new Rect(40, 120, 420, 10);
        private float _nextPolicyCheck;

        private float _rateStart;
        private uint _rateStartFrame;
        private float _framesPerSecond;

        // Benchmark: windows alternate parallel on/off; index -1 means warming up.
        private bool _benchRunning;
        private int _benchWindow;
        private float _benchWindowStart;
        private uint _benchWindowFrame;
        private int _benchWindowRenderFrame;
        private readonly List<float> _benchOn = new List<float>();
        private readonly List<float> _benchOff = new List<float>();
        private readonly List<float> _renderOn = new List<float>();
        private readonly List<float> _renderOff = new List<float>();
        private string _benchResult;

        public static void Create()
        {
            Destroy();
            s_host = new GameObject("Superthread");
            var overlay = s_host.AddComponent<Overlay>();
            // "-superthread-bench" or "-superthread-bench=2": runs unattended at speed 3 or the given speed.
            var argument = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith(BenchArgument, StringComparison.Ordinal));
            if (argument != null)
            {
                string[] parts = argument.Split('=');
                int speed = parts.Length == 2 && int.TryParse(parts[1], out int s) ? Mathf.Clamp(s, 1, 3) : 3;
                Singleton<SimulationManager>.instance.SelectedSimulationSpeed = speed;
                overlay.StartBenchmark();
            }
        }

        public static void Destroy()
        {
            if (s_host != null) UnityEngine.Object.Destroy(s_host);
            s_host = null;
            Engine.Bypass = false;
            MainThreadProfiler.Stop();
        }

        private static uint CurrentFrame => Singleton<SimulationManager>.instance.m_currentFrameIndex;

        // Runs on the first frame, after every mod's OnLevelLoaded: some add their patches there.
        private IEnumerator Start()
        {
            if (Engine.Active) SafetyPolicy.Evaluate();
            // The game has a single message panel, so showing ours would replace another mod's message.
            while (UIView.library.Get("ExceptionPanel").isVisible) yield return null;
            LoadNotice.Show();
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.P) && (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) &&
                (Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)))
                _visible = !_visible;

            float now = Time.realtimeSinceStartup;
            if (now >= _nextPolicyCheck)
            {
                _nextPolicyCheck = now + PolicyInterval;
                if (Engine.Active) SafetyPolicy.EvaluateInBackground();
                RenderStage.CheckPatches();
            }

            if (now - _rateStart >= 1f)
            {
                uint frame = CurrentFrame;
                _framesPerSecond = (frame - _rateStartFrame) / (now - _rateStart);
                _rateStart = now;
                _rateStartFrame = frame;
            }

            if (_benchRunning) StepBenchmark(now);
        }

        private void StartBenchmark()
        {
            if (!Engine.Active)
            {
                _benchResult = "Parallel simulation is off: " + Engine.DisabledReason;
                return;
            }
            _benchRunning = true;
            _benchWindow = -1;
            _benchWindowStart = Time.realtimeSinceStartup;
            _benchWindowFrame = CurrentFrame;
            _benchWindowRenderFrame = Time.frameCount;
            _benchOn.Clear();
            _benchOff.Clear();
            _renderOn.Clear();
            _renderOff.Clear();
            _benchResult = null;
            Engine.Bypass = false;
            // Profiling patches hundreds of methods and slows rendering in both modes, so it is opt-in.
            if (Environment.GetCommandLineArgs().Contains(ProfileArgument)) MainThreadProfiler.Start();
            var sim = Singleton<SimulationManager>.instance;
            Log.Info($"Benchmark started at {(sim.SimulationPaused ? "pause" : "speed " + sim.SelectedSimulationSpeed)}; keep the game unpaused at the speed you want to measure");
        }

        private void StepBenchmark(float now)
        {
            float elapsed = now - _benchWindowStart;
            if (_benchWindow < 0 ? elapsed < BenchWarmup : elapsed < BenchWindow) return;

            uint frame = CurrentFrame;
            if (_benchWindow >= 0)
            {
                float rate = (frame - _benchWindowFrame) / elapsed;
                float render = (Time.frameCount - _benchWindowRenderFrame) / elapsed;
                (Engine.Bypass ? _benchOff : _benchOn).Add(rate);
                (Engine.Bypass ? _renderOff : _renderOn).Add(render);
                Log.Info($"Benchmark window {_benchWindow + 1}/{BenchRounds * 2}: parallel {(Engine.Bypass ? "off" : "on")}, {rate:F1} simulation frames/s, {render:F1} rendered frames/s");
                MainThreadProfiler.EndWindow(!Engine.Bypass, Time.frameCount - _benchWindowRenderFrame);
            }
            else
            {
                MainThreadProfiler.ResetWindow();
            }
            _benchWindow++;
            if (_benchWindow == BenchRounds * 2 || !Engine.Active)
            {
                FinishBenchmark();
                return;
            }
            // Off, on, off, on... so a city that slowly gets busier does not favour either side.
            Engine.Bypass = _benchWindow % 2 == 0;
            _benchWindowStart = now;
            _benchWindowFrame = frame;
            _benchWindowRenderFrame = Time.frameCount;
        }

        private void FinishBenchmark()
        {
            _benchRunning = false;
            Engine.Bypass = false;
            MainThreadProfiler.Stop();
            if (_benchOn.Count == 0 || _benchOff.Count == 0)
            {
                _benchResult = "Benchmark stopped early";
                return;
            }
            float on = _benchOn.Average(), off = _benchOff.Average();
            _benchResult = $"Parallel off {off:F1} frames/s, on {on:F1} frames/s ({(off > 0 ? on / off : 0):F2}x); " +
                           $"rendering {_renderOff.Average():F1} vs {_renderOn.Average():F1} FPS";
            Log.Info("Benchmark result: " + _benchResult);
        }

        private void OnGUI()
        {
            if (!_visible) return;
            _window = GUILayout.Window(0x43505246, _window, DrawWindow, "Superthread");
        }

        private void DrawWindow(int id)
        {
            var sim = Singleton<SimulationManager>.instance;
            GUILayout.Label(Engine.Active ? (Engine.Bypass ? "Parallel simulation: paused for benchmark" : "Parallel simulation: on") : "Parallel simulation: off (" + Engine.DisabledReason + ")");
            string managers = SlowestManagers(out float workMs);
            // The simulation profiler times a whole tick (4 frames at speed 3); manager steps are per frame.
            GUILayout.Label($"Simulation: {_framesPerSecond:F0} frames/s, {workMs:F2} ms of work per frame ({(sim.SimulationPaused ? "paused" : "speed " + sim.SelectedSimulationSpeed)})");
            bool on = Engine.Active && !Engine.Bypass;
            DrawStage("Vehicles", VehicleStage.Instance.Stats, on && Settings.Current.ParallelVehicles);
            DrawStage("Pedestrians", CitizenInstanceStage.Instance.Stats, on && Settings.Current.ParallelCitizens);
            var immaterial = ImmaterialStage.Stats;
            GUILayout.Label("Land value and coverage: " + (on && Settings.Current.ParallelImmaterial && SafetyPolicy.Current.Immaterial
                ? $"{immaterial.Entities} cells per frame, {immaterial.Locks} locks, {immaterial.AverageMs:F2} ms" : "one by one"));
            GUILayout.Label($"Pathfinding: {PathfindThreads.Count} threads, busiest queue {PathfindThrottling.MaxQueue}, throttle {Settings.Current.PathfindThrottle}");

            GUILayout.Space(6);
            GUILayout.Label("Slowest managers (average step):");
            GUILayout.Label(managers);

            var reasons = SafetyPolicy.Current.Reasons;
            if (reasons.Count > 0)
            {
                GUILayout.Space(6);
                GUILayout.Label("Patches by mods that were not reviewed:");
                GUILayout.Label(string.Join("\n", reasons.Take(8).ToArray()) + (reasons.Count > 8 ? $"\n... {reasons.Count - 8} more in output_log.txt" : ""));
            }

            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_benchRunning ? $"Benchmarking ({_benchWindow + 1}/{BenchRounds * 2})..." : "Run A/B benchmark (~2 min)") && !_benchRunning)
                StartBenchmark();
            if (_benchRunning && GUILayout.Button("Stop")) FinishBenchmark();
            GUILayout.EndHorizontal();
            if (_benchResult != null) GUILayout.Label(_benchResult);
            GUI.DragWindow();
        }

        // The stages only update their statistics while they run in parallel.
        private static void DrawStage(string name, StageStats stats, bool on)
        {
            GUILayout.Label(!on ? name + ": one by one" : $"{name}: {stats.Entities} per frame, {stats.Parallel} parallel in {stats.Tiles} tiles, {stats.Locks} locks, {stats.AverageMs:F2} ms");
        }

        private static string SlowestManagers(out float totalMs)
        {
            totalMs = 0;
            SimulationManager.GetManagers(out var managers, out int count);
            if (managers == null) return "";
            var rows = new List<KeyValuePair<string, int>>();
            for (int i = 0; i < count; i++)
            {
                // Some mods, such as Broken Node Detector, leave a destroyed manager registered after a return to the main menu.
                if (managers[i] is UnityEngine.Object manager && manager == null) continue;
                var profiler = managers[i]?.GetSimulationProfiler();
                if (profiler != null) rows.Add(new KeyValuePair<string, int>(managers[i].GetName(), profiler.m_averageStepDuration));
            }
            totalMs = rows.Sum(r => r.Value) / 1000f;
            var text = new StringBuilder();
            foreach (var row in rows.OrderByDescending(r => r.Value).Take(6))
                text.AppendLine($"{row.Key}: {row.Value / 1000f:F2} ms");
            return text.ToString().TrimEnd();
        }
    }
}
