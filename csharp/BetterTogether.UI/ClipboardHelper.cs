using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using BepInEx.Logging;
using UnityEngine;

namespace BetterTogether.UI
{
    /// <summary>
    /// Cross-platform clipboard bridge for Windows, macOS, Linux Wayland (`wl-copy` / `wl-paste`),
    /// and Linux X11 (`xsel` / `xclip`), including Steam Linux Runtime environment sanitization.
    /// Linux external writes run asynchronously off Unity's main thread and reap child processes cleanly.
    /// </summary>
    internal static class ClipboardHelper
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static string _inMemoryFallback = string.Empty;

        private static bool IsLinux =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

        public static bool SetText(string? value, ManualLogSource? log = null)
        {
            string text = value ?? string.Empty;
            _inMemoryFallback = text;

            // 1. Always update Unity's native systemCopyBuffer on the main thread (authoritative on Windows & macOS)
            bool unityOk = false;
            try
            {
                GUIUtility.systemCopyBuffer = text;
                unityOk = true;
            }
            catch (Exception ex)
            {
                log?.LogDebug($"GUIUtility.systemCopyBuffer write failed: {ex.Message}");
            }

            if (!IsLinux)
            {
                log?.LogInfo($"ClipboardHelper.SetText(len={text.Length}) -> ok={unityOk} via GUIUtility.systemCopyBuffer");
                return unityOk;
            }

            // 2. On Linux, offload external clipboard publication to a background thread so Unity never stalls.
            string[] waylandDisplays = DetectWaylandDisplays();
            string? x11Display = Environment.GetEnvironmentVariable("DISPLAY");

            _ = Task.Run(() =>
            {
                bool extOk = false;
                string methodUsed = "none";

                for (int i = 0; i < waylandDisplays.Length && !extOk; i++)
                {
                    string wd = waylandDisplays[i];
                    if (TryWriteExternalClipboard(ResolveLinuxTool("wl-copy"), string.Empty, text, wd, log))
                    {
                        extOk = true;
                        methodUsed = $"wl-copy({wd})";
                    }
                }

                if (!extOk && !string.IsNullOrEmpty(x11Display))
                {
                    // Prefer xsel first because it daemonizes and exits immediately without lingering child handles.
                    if (TryWriteExternalClipboard(ResolveLinuxTool("xsel"), "--clipboard --input", text, null, log))
                    {
                        extOk = true;
                        methodUsed = "xsel";
                    }
                    else if (TryWriteXclipDetached(text, log))
                    {
                        extOk = true;
                        methodUsed = "xclip";
                    }
                }

                if (!extOk && unityOk)
                {
                    extOk = true;
                    methodUsed = "GUIUtility.systemCopyBuffer(linux)";
                }

                log?.LogInfo($"ClipboardHelper.SetText(len={text.Length}) -> ok={extOk} via {methodUsed}");
            });

            return true;
        }

        /// <summary>
        /// Reads clipboard text without blocking Unity's main thread on Linux external tools.
        /// Must be initiated from Unity's main thread so `GUIUtility.systemCopyBuffer` is captured safely.
        /// </summary>
        public static Task<string> GetTextAsync(ManualLogSource? log = null)
        {
            string unityBuf = string.Empty;
            try
            {
                unityBuf = GUIUtility.systemCopyBuffer ?? string.Empty;
            }
            catch { }

            if (!IsLinux)
            {
                if (!string.IsNullOrWhiteSpace(unityBuf))
                    return Task.FromResult(unityBuf);
                return Task.FromResult(string.Empty);
            }

            string[] waylandDisplays = DetectWaylandDisplays();
            string? x11Display = Environment.GetEnvironmentVariable("DISPLAY");

            return Task.Run(() =>
            {
                bool osQueried = false;

                for (int i = 0; i < waylandDisplays.Length; i++)
                {
                    if (TryReadExternalClipboard(ResolveLinuxTool("wl-paste"), "--no-newline", waylandDisplays[i], log, out string? wl))
                    {
                        osQueried = true;
                        if (!string.IsNullOrWhiteSpace(wl))
                            return wl!;
                        break;
                    }
                }

                if (!osQueried && !string.IsNullOrEmpty(x11Display))
                {
                    if (TryReadExternalClipboard(ResolveLinuxTool("xsel"), "--clipboard --output", null, log, out string? xs))
                    {
                        osQueried = true;
                        if (!string.IsNullOrWhiteSpace(xs))
                            return xs!;
                    }
                    else if (TryReadExternalClipboard(ResolveLinuxTool("xclip"), "-selection clipboard -o", null, log, out string? xc))
                    {
                        osQueried = true;
                        if (!string.IsNullOrWhiteSpace(xc))
                            return xc!;
                    }
                }

                if (!string.IsNullOrWhiteSpace(unityBuf))
                    return unityBuf;

                if (!osQueried && !string.IsNullOrWhiteSpace(_inMemoryFallback))
                    return _inMemoryFallback;

                return string.Empty;
            });
        }

        public static string GetText(ManualLogSource? log = null)
        {
            bool osClipboardQueriedSuccessfully = false;

            // 1. On Linux, read directly from Wayland / X11 compositor first so room codes copied
            //    outside the game (Steam chat, Discord, browser) are always seen immediately.
            if (IsLinux)
            {
                string[] waylandDisplays = DetectWaylandDisplays();
                string? x11Display = Environment.GetEnvironmentVariable("DISPLAY");

                for (int i = 0; i < waylandDisplays.Length; i++)
                {
                    if (TryReadExternalClipboard(ResolveLinuxTool("wl-paste"), "--no-newline", waylandDisplays[i], log, out string? wl))
                    {
                        osClipboardQueriedSuccessfully = true;
                        if (!string.IsNullOrWhiteSpace(wl))
                            return wl!;
                        break;
                    }
                }

                if (!osClipboardQueriedSuccessfully && !string.IsNullOrEmpty(x11Display))
                {
                    if (TryReadExternalClipboard(ResolveLinuxTool("xsel"), "--clipboard --output", null, log, out string? xs))
                    {
                        osClipboardQueriedSuccessfully = true;
                        if (!string.IsNullOrWhiteSpace(xs))
                            return xs!;
                    }
                    else if (TryReadExternalClipboard(ResolveLinuxTool("xclip"), "-selection clipboard -o", null, log, out string? xc))
                    {
                        osClipboardQueriedSuccessfully = true;
                        if (!string.IsNullOrWhiteSpace(xc))
                            return xc!;
                    }
                }
            }

            // 2. Standard Unity clipboard (primary on Windows & macOS, fallback on Linux)
            try
            {
                string unityBuf = GUIUtility.systemCopyBuffer;
                if (!string.IsNullOrWhiteSpace(unityBuf))
                    return unityBuf;
                if (!IsLinux)
                    osClipboardQueriedSuccessfully = true;
            }
            catch { }

            // 3. Only fall back to in-memory buffer if OS clipboard could not be queried at all.
            if (!osClipboardQueriedSuccessfully && !string.IsNullOrWhiteSpace(_inMemoryFallback))
                return _inMemoryFallback;

            return string.Empty;
        }

        private static string ResolveLinuxTool(string toolName)
        {
            // 1. Probe $PATH dynamically first (supports NixOS, Guix, Homebrew, custom prefixes)
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                string[] dirs = pathEnv.Split(':');
                for (int i = 0; i < dirs.Length; i++)
                {
                    string dir = dirs[i];
                    if (string.IsNullOrEmpty(dir)) continue;
                    string candidate = Path.Combine(dir, toolName);
                    if (File.Exists(candidate)) return candidate;
                }
            }

            // 2. Fallback to host-mounted / standard system dirs (Steam Pressure Vessel / Flatpak)
            string[] fallbacks = { "/run/host/usr/bin", "/usr/bin", "/usr/local/bin" };
            for (int i = 0; i < fallbacks.Length; i++)
            {
                string candidate = Path.Combine(fallbacks[i], toolName);
                if (File.Exists(candidate)) return candidate;
            }

            return toolName;
        }

        private static string[] DetectWaylandDisplays()
        {
            string? env = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
            if (!string.IsNullOrEmpty(env))
                return new[] { env! };

            // Respect pure X11 sessions so we don't hit stale wayland sockets.
            string? sessionType = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
            if (string.Equals(sessionType, "x11", StringComparison.OrdinalIgnoreCase))
                return Array.Empty<string>();

            // Steam sometimes unsets WAYLAND_DISPLAY when launching XWayland games;
            // probe XDG_RUNTIME_DIR and prefer sockets that have an active `.lock` file.
            try
            {
                string? runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                if (!string.IsNullOrEmpty(runtimeDir) && Directory.Exists(runtimeDir))
                {
                    string[] candidates = Directory.GetFiles(runtimeDir, "wayland-*");
                    var withLock = new List<string>();
                    var withoutLock = new List<string>();
                    for (int i = 0; i < candidates.Length; i++)
                    {
                        string path = candidates[i];
                        string name = Path.GetFileName(path);
                        if (name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (File.Exists(path + ".lock"))
                            withLock.Add(name);
                        else
                            withoutLock.Add(name);
                    }
                    withLock.Sort(StringComparer.Ordinal);
                    withoutLock.Sort(StringComparer.Ordinal);
                    withLock.AddRange(withoutLock);
                    return withLock.ToArray();
                }
            }
            catch { }

            return Array.Empty<string>();
        }

        private static void SanitizeSteamEnvironment(ProcessStartInfo psi, string? waylandDisplay)
        {
            psi.Environment.Remove("LD_PRELOAD");
            psi.Environment.Remove("LD_LIBRARY_PATH");
            if (!string.IsNullOrEmpty(waylandDisplay))
                psi.Environment["WAYLAND_DISPLAY"] = waylandDisplay!;
        }

        private static bool TryWriteExternalClipboard(
            string fileName,
            string arguments,
            string text,
            string? waylandDisplay,
            ManualLogSource? log)
        {
            try
            {
                // Do NOT redirect stdout/stderr: wl-copy / xsel daemonize to serve clipboard requests.
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false,
                };
                SanitizeSteamEnvironment(psi, waylandDisplay);

                using Process? proc = Process.Start(psi);
                if (proc == null) return false;

                byte[] bytes = Utf8NoBom.GetBytes(text);
                proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                proc.StandardInput.BaseStream.Flush();
                proc.StandardInput.Close();

                if (proc.WaitForExit(1200))
                    return proc.ExitCode == 0;

                // Timed out (hung daemon): kill & reap so we never leave zombies or false positives.
                try { proc.Kill(); } catch { }
                try { proc.WaitForExit(200); } catch { }
                return false;
            }
            catch (Exception ex)
            {
                log?.LogDebug($"External clipboard write ({fileName}) failed: {ex.Message}");
                return false;
            }
        }

        private static bool TryWriteXclipDetached(string text, ManualLogSource? log)
        {
            try
            {
                string xclipPath = ResolveLinuxTool("xclip");
                // Double-fork via /bin/sh so xclip is reparented to init and never becomes a zombie child of Unity.
                var psi = new ProcessStartInfo
                {
                    FileName = "/bin/sh",
                    Arguments = $"-c '\"{xclipPath}\" -selection clipboard >/dev/null 2>&1'",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false,
                };
                SanitizeSteamEnvironment(psi, null);

                using Process? proc = Process.Start(psi);
                if (proc == null) return false;

                byte[] bytes = Utf8NoBom.GetBytes(text);
                proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                proc.StandardInput.BaseStream.Flush();
                proc.StandardInput.Close();

                if (proc.WaitForExit(800))
                    return proc.ExitCode == 0;

                try { proc.Kill(); } catch { }
                try { proc.WaitForExit(200); } catch { }
                return false;
            }
            catch (Exception ex)
            {
                log?.LogDebug($"External clipboard write (xclip) failed: {ex.Message}");
                return false;
            }
        }

        private static bool TryReadExternalClipboard(
            string fileName,
            string arguments,
            string? waylandDisplay,
            ManualLogSource? log,
            out string? result)
        {
            result = null;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = false,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                SanitizeSteamEnvironment(psi, waylandDisplay);

                using Process? proc = Process.Start(psi);
                if (proc == null) return false;

                Task<string> readTask = proc.StandardOutput.ReadToEndAsync();
                if (!readTask.Wait(350))
                {
                    try { proc.Kill(); } catch { }
                    try { proc.WaitForExit(200); } catch { }
                    _ = readTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    return false;
                }

                proc.WaitForExit(150);
                if (proc.HasExited && proc.ExitCode != 0)
                {
                    // `wl-paste` returns exit code 1 when clipboard is simply empty/non-text — treat as empty rather than error.
                    result = string.Empty;
                    return false;
                }

                result = readTask.Result;
                return true;
            }
            catch (Exception ex)
            {
                log?.LogDebug($"External clipboard read ({fileName}) failed: {ex.Message}");
                return false;
            }
        }
    }
}
