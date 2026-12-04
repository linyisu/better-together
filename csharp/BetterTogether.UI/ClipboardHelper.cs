using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace BetterTogether.UI
{
    /// <summary>
    /// Cross-platform clipboard bridge for Windows, macOS, Linux Wayland (`wl-copy` / `wl-paste`),
    /// and Linux X11 (`xclip` / `xsel`), including Steam Linux Runtime (`LD_PRELOAD` / `LD_LIBRARY_PATH`
    /// sanitization so host clipboard utilities never fail or hang on inherited pipes).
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
            bool anySucceeded = false;
            string methodUsed = "none";

            // 1. Always update Unity's native systemCopyBuffer (authoritative on Windows & macOS)
            try
            {
                GUIUtility.systemCopyBuffer = text;
                if (!IsLinux)
                {
                    anySucceeded = true;
                    methodUsed = "GUIUtility.systemCopyBuffer";
                }
            }
            catch (Exception ex)
            {
                log?.LogDebug($"GUIUtility.systemCopyBuffer write failed: {ex.Message}");
            }

            // 2. On Linux, explicitly push to Wayland (`wl-copy`) or X11 (`xclip` / `xsel`),
            //    because Unity's X11/XWayland player frequently fails to publish clipboard ownership.
            if (IsLinux)
            {
                string? waylandDisplay = DetectWaylandDisplay();
                string? x11Display = Environment.GetEnvironmentVariable("DISPLAY");

                if (!string.IsNullOrEmpty(waylandDisplay))
                {
                    if (TryWriteExternalClipboard(ResolveLinuxTool("wl-copy"), string.Empty, text, waylandDisplay, log))
                    {
                        anySucceeded = true;
                        methodUsed = $"wl-copy({waylandDisplay})";
                    }
                }

                if (!anySucceeded && !string.IsNullOrEmpty(x11Display))
                {
                    if (TryWriteExternalClipboard(ResolveLinuxTool("xclip"), "-selection clipboard", text, null, log))
                    {
                        anySucceeded = true;
                        methodUsed = "xclip";
                    }
                    else if (TryWriteExternalClipboard(ResolveLinuxTool("xsel"), "--clipboard --input", text, null, log))
                    {
                        anySucceeded = true;
                        methodUsed = "xsel";
                    }
                }

                if (!anySucceeded)
                {
                    // Check if GUIUtility at least retained it inside Unity
                    try
                    {
                        if (GUIUtility.systemCopyBuffer == text)
                        {
                            anySucceeded = true;
                            methodUsed = "GUIUtility.systemCopyBuffer(linux)";
                        }
                    }
                    catch { }
                }
            }

            // 3. Persist local cache file as last-resort fallback (e.g. headless/sandboxed sessions)
            WriteCacheFallback(text);

            log?.LogInfo($"ClipboardHelper.SetText(len={text.Length}) -> ok={anySucceeded} via {methodUsed}");
            return anySucceeded;
        }

        public static string GetText(ManualLogSource? log = null)
        {
            // 1. On Linux, read directly from Wayland / X11 compositor first so room codes copied
            //    outside the game (Steam chat, Discord, browser) are always seen immediately.
            if (IsLinux)
            {
                string? waylandDisplay = DetectWaylandDisplay();
                string? x11Display = Environment.GetEnvironmentVariable("DISPLAY");

                if (!string.IsNullOrEmpty(waylandDisplay))
                {
                    string? wl = TryReadExternalClipboard(ResolveLinuxTool("wl-paste"), "--no-newline", waylandDisplay, log);
                    if (!string.IsNullOrWhiteSpace(wl))
                        return wl!;
                }

                if (!string.IsNullOrEmpty(x11Display))
                {
                    string? xc = TryReadExternalClipboard(ResolveLinuxTool("xclip"), "-selection clipboard -o", null, log);
                    if (!string.IsNullOrWhiteSpace(xc))
                        return xc!;

                    string? xs = TryReadExternalClipboard(ResolveLinuxTool("xsel"), "--clipboard --output", null, log);
                    if (!string.IsNullOrWhiteSpace(xs))
                        return xs!;
                }
            }

            // 2. Standard Unity clipboard (primary on Windows & macOS)
            try
            {
                string unityBuf = GUIUtility.systemCopyBuffer;
                if (!string.IsNullOrWhiteSpace(unityBuf))
                    return unityBuf;
            }
            catch { }

            // 3. Fallback to in-process or cached ticket if OS clipboard was inaccessible
            if (!string.IsNullOrWhiteSpace(_inMemoryFallback))
                return _inMemoryFallback;

            return ReadCacheFallback();
        }

        private static string ResolveLinuxTool(string toolName)
        {
            string p1 = "/usr/bin/" + toolName;
            if (File.Exists(p1)) return p1;

            string p2 = "/run/host/usr/bin/" + toolName;
            if (File.Exists(p2)) return p2;

            string p3 = "/usr/local/bin/" + toolName;
            if (File.Exists(p3)) return p3;

            return toolName;
        }

        private static string? DetectWaylandDisplay()
        {
            string? env = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
            if (!string.IsNullOrEmpty(env))
                return env;

            // Steam sometimes unsets WAYLAND_DISPLAY when launching X11/XWayland games;
            // probe XDG_RUNTIME_DIR (e.g. /run/user/1000/wayland-1) so wl-copy still reaches the compositor!
            try
            {
                string? runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                if (!string.IsNullOrEmpty(runtimeDir) && Directory.Exists(runtimeDir))
                {
                    string[] candidates = Directory.GetFiles(runtimeDir, "wayland-*");
                    Array.Sort(candidates, StringComparer.Ordinal);
                    for (int i = 0; i < candidates.Length; i++)
                    {
                        string name = Path.GetFileName(candidates[i]);
                        if (!name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                            return name;
                    }
                }
            }
            catch { }

            return null;
        }

        private static void SanitizeSteamEnvironment(ProcessStartInfo psi, string? waylandDisplay)
        {
            // Remove Steam Overlay LD_PRELOAD and Steam Runtime LD_LIBRARY_PATH so host
            // binaries (`/usr/bin/wl-copy`, `wl-paste`, `xclip`) never fail with symbol errors.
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
                // IMPORTANT: Do NOT redirect stdout/stderr here! `wl-copy` and `xclip` fork a
                // background daemon to serve clipboard requests; redirecting stdout/stderr would
                // keep pipes open in the child daemon and block process teardown.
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

                if (proc.WaitForExit(350))
                    return proc.ExitCode == 0;

                // `xclip` may stay resident holding the X11 selection; if it didn't fail immediately, treat as success.
                return !proc.HasExited;
            }
            catch (Exception ex)
            {
                log?.LogDebug($"External clipboard write ({fileName}) failed: {ex.Message}");
                return false;
            }
        }

        private static string? TryReadExternalClipboard(
            string fileName,
            string arguments,
            string? waylandDisplay,
            ManualLogSource? log)
        {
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
                if (proc == null) return null;

                var readTask = proc.StandardOutput.ReadToEndAsync();
                if (!readTask.Wait(350))
                {
                    try { proc.Kill(); } catch { }
                    return null;
                }

                proc.WaitForExit(100);
                if (proc.HasExited && proc.ExitCode != 0)
                    return null;

                return readTask.Result;
            }
            catch (Exception ex)
            {
                log?.LogDebug($"External clipboard read ({fileName}) failed: {ex.Message}");
                return null;
            }
        }

        private static string GetCacheFilePath()
        {
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(baseDir))
                baseDir = Path.GetTempPath();
            return Path.Combine(baseDir, "better-together", "last_room_ticket.txt");
        }

        private static void WriteCacheFallback(string text)
        {
            try
            {
                string path = GetCacheFilePath();
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(path, text, Utf8NoBom);
            }
            catch { }
        }

        private static string ReadCacheFallback()
        {
            try
            {
                string path = GetCacheFilePath();
                if (File.Exists(path))
                    return File.ReadAllText(path, Encoding.UTF8);
            }
            catch { }
            return string.Empty;
        }
    }
}
