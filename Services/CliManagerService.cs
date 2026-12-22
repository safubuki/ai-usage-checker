using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

public class CliManagerService
{
    private static readonly TimeSpan BackgroundProbeTimeout = TimeSpan.FromSeconds(20);

    public event Action<string>? LogOutputReceived;

    private readonly string _userProfile;
    private readonly string _npmGlobalPath;
    private readonly string _localBinPath;
    private readonly string _grokBinPath;
    private readonly string _agyBinPath;
    private readonly string _geminiBinPath;
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(5) };

    public CliManagerService()
    {
        _userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _npmGlobalPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
        _localBinPath = Path.Combine(_userProfile, ".local", "bin");
        _grokBinPath = Path.Combine(_userProfile, ".grok", "bin");
        _agyBinPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin");
        _geminiBinPath = Path.Combine(_userProfile, ".gemini", "bin");
    }

    private void Log(string message)
    {
        LogOutputReceived?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");
    }

    public async Task CheckCliStatusAsync(CliInfo cli)
    {
        cli.IsBusy = true;
        cli.StatusMessage = "状態を確認中...";
        Log($"[{cli.Name}] 状態を確認中...");

        try
        {
            // 1. 実行ファイルの探索
            var exePath = await Task.Run(() => FindExecutable(cli.CommandName));
            if (!string.IsNullOrEmpty(exePath))
            {
                cli.IsInstalled = true;
                cli.ExecutablePath = exePath;

                // 導入済みバージョンと最新バージョンは互いに依存しないため、同時に確認する
                var latestTask = GetLatestVersionAsync(cli);
                var version = await GetInstalledVersionAsync(exePath, cli.CommandName, cli.Name);
                cli.InstalledVersion = version;
                Log($"[{cli.Name}] インストール済み: {version} ({exePath})");

                var latest = await latestTask;
                if (!string.IsNullOrEmpty(latest))
                {
                    cli.LatestVersion = latest;
                    cli.HasUpdate = CompareVersions(cli.InstalledVersion, latest);
                    if (cli.HasUpdate)
                    {
                        cli.StatusMessage = $"更新があります (最新: v{latest})";
                        Log($"[{cli.Name}] に新しいバージョンがあります: {latest}");
                    }
                    else
                    {
                        cli.StatusMessage = "最新バージョンです";
                    }
                }
                else
                {
                    cli.StatusMessage = "最新バージョン確認完了";
                }

                // 各AIツールのログイン状態の確認
                if (cli.CommandName.Equals("codex", StringComparison.OrdinalIgnoreCase))
                {
                    cli.IsLoggedIn = CodexQuotaClient.IsAuthFileExists();
                    if (!cli.IsLoggedIn)
                    {
                        cli.StatusMessage = "未ログイン ('codex login' が必要)";
                        Log($"[{cli.Name}] は未ログイン状態です (~/.codex/auth.json 未検出)");
                    }
                }
                else if (cli.CommandName.Equals("claude", StringComparison.OrdinalIgnoreCase))
                {
                    cli.IsLoggedIn = ClaudeQuotaClient.IsConfigExists();
                    if (!cli.IsLoggedIn)
                    {
                        cli.StatusMessage = "未ログイン ('claude auth login' が必要)";
                        Log($"[{cli.Name}] は未ログイン状態です (~/.claude.json 未検出)");
                    }
                }
                else if (cli.CommandName.Equals("grok", StringComparison.OrdinalIgnoreCase))
                {
                    cli.IsLoggedIn = GrokQuotaClient.IsAuthFileExists();
                    if (!cli.IsLoggedIn)
                    {
                        cli.StatusMessage = "未ログイン ('grok' 認証が必要)";
                        Log($"[{cli.Name}] は未ログイン状態です (~/.grok/auth.json 未検出)");
                    }
                }
                else if (cli.CommandName.Equals("copilot", StringComparison.OrdinalIgnoreCase))
                {
                    cli.IsLoggedIn = await Task.Run(CopilotQuotaClient.IsGhAuth);
                    if (!cli.IsLoggedIn)
                    {
                        cli.StatusMessage = "未ログイン ('gh auth login' が必要)";
                        Log($"[{cli.Name}] は未ログイン状態です ('gh auth status' 未認証)");
                    }
                }
                else if (cli.CommandName.Equals("agy", StringComparison.OrdinalIgnoreCase))
                {
                    cli.IsLoggedIn = IsAntigravityAuthExists();
                    if (!cli.IsLoggedIn)
                    {
                        cli.StatusMessage = "未ログイン ('agy' 認証が必要)";
                        Log($"[{cli.Name}] は未ログイン状態です (~/.gemini 認証情報未検出)");
                    }
                }
                else if (cli.CommandName.Equals("gemini", StringComparison.OrdinalIgnoreCase))
                {
                    cli.IsLoggedIn = true;
                }
            }
            else
            {
                cli.IsInstalled = false;
                cli.IsLoggedIn = false;
                cli.InstalledVersion = "";
                cli.ExecutablePath = "";
                cli.HasUpdate = false;
                cli.StatusMessage = "未インストール";
                Log($"[{cli.Name}] はインストールされていません");

                // 未インストールでも最新バージョン情報を取得
                var latest = await GetLatestVersionAsync(cli);
                if (!string.IsNullOrEmpty(latest))
                {
                    cli.LatestVersion = latest;
                }
            }
        }
        catch (Exception ex)
        {
            cli.StatusMessage = $"確認失敗: {ex.Message}";
            Log($"[{cli.Name}] の確認中にエラー: {ex.Message}");
        }
        finally
        {
            cli.IsBusy = false;
        }
    }

    public async Task<bool> LoginCliAsync(CliInfo cli)
    {
        cli.IsBusy = true;
        cli.StatusMessage = "ログイン認証を開始中...";
        Log($"=== {cli.Name} のログイン認証を開始します ===");

        try
        {
            var (commandName, loginArguments) = cli.CommandName.ToLowerInvariant() switch
            {
                "codex" => ("codex", "login"),
                "claude" => ("claude", "auth login"),
                "grok" => ("grok", ""),
                "copilot" => ("gh", "auth login -w -p https"),
                "agy" => ("agy", ""),
                "gemini" => ("gemini", ""),
                _ => throw new NotSupportedException($"{cli.Name} の認証起動には対応していません。")
            };

            var executablePath = await Task.Run(() =>
                commandName.Equals(cli.CommandName, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(cli.ExecutablePath)
                    ? cli.ExecutablePath
                    : FindExecutable(commandName));
            if (string.IsNullOrEmpty(executablePath))
            {
                throw new FileNotFoundException($"認証に必要な {commandName} が見つかりません。");
            }

            Log($"[{cli.Name}] 認証用の対話コンソールを起動します ({executablePath})...");
            var psi = CreateLoginStartInfo(executablePath, loginArguments);
            psi.WorkingDirectory = _userProfile;
            using var process = Process.Start(psi);
            if (process == null)
            {
                throw new InvalidOperationException("認証コンソールを起動できませんでした。");
            }

            // 起動成功と認証完了は別。既存の認証ファイルは期限切れでも残るため、
            // 完了判定は認証後の利用状況再取得で行う。
            cli.StatusMessage = "認証画面を開きました。完了後に「利用量再取得」を押してください。";
            Log($"[{cli.Name}] {cli.StatusMessage}");
            return true;
        }
        catch (Exception ex)
        {
            cli.StatusMessage = $"ログイン起動失敗: {ex.Message}";
            Log($"[{cli.Name}] ログイン起動中にエラー: {ex.Message}");
            return false;
        }
        finally
        {
            cli.IsBusy = false;
        }
    }

    private static ProcessStartInfo CreateLoginStartInfo(string executablePath, string loginArguments)
    {
        var argumentsSuffix = string.IsNullOrEmpty(loginArguments) ? "" : $" {loginArguments}";
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /s /k \"\"{executablePath}\"{argumentsSuffix}\"",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Normal
        };

        if (Path.GetExtension(executablePath).Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            // npm の PowerShell shim しか見つからない場合も対話ウィンドウで実行する。
            var escapedPath = executablePath.Replace("'", "''");
            psi.FileName = "powershell.exe";
            psi.Arguments = $"-NoProfile -NoExit -Command \"& '{escapedPath}'{argumentsSuffix}\"";
        }

        return psi;
    }

    public async Task<bool> InstallCliAsync(CliInfo cli)
    {
        cli.IsBusy = true;
        cli.StatusMessage = "インストール中...";
        Log($"[{cli.Name}] のインストールを開始します ({cli.PackageName})");

        try
        {
            string command;
            string args;

            if (cli.CommandName == "agy")
            {
                // Antigravity CLI 公式インストーラ
                command = "powershell.exe";
                args = "-NoProfile -ExecutionPolicy Bypass -Command \"irm https://antigravity.google/cli/install.ps1 | iex\"";
            }
            else if (cli.CommandName == "grok")
            {
                // grokのインストーラ
                command = "powershell.exe";
                args = "-NoProfile -ExecutionPolicy Bypass -Command \"irm https://grok.x.ai/install.ps1 | iex\"";
            }
            else
            {
                // npm パッケージ
                command = "cmd.exe";
                args = $"/c npm install -g {cli.PackageName}@latest";
            }

            var result = await RunProcessAsync(command, args, cli.Name);
            if (result.ExitCode == 0)
            {
                Log($"[{cli.Name}] のインストールが完了しました！");
                await CheckCliStatusAsync(cli);
                return true;
            }
            else
            {
                cli.StatusMessage = "インストールに失敗しました";
                Log($"[{cli.Name}] インストール失敗 (終了コード: {result.ExitCode}): {result.Error}");
                return false;
            }
        }
        catch (Exception ex)
        {
            cli.StatusMessage = $"インストール例外: {ex.Message}";
            Log($"[{cli.Name}] インストール中に例外: {ex.Message}");
            return false;
        }
        finally
        {
            cli.IsBusy = false;
        }
    }

    /// <summary>
    /// 同時に更新してよいかの区分。同じ区分のCLIは1件ずつ、違う区分のCLIは同時に更新できる。
    /// npm は1つのグローバルフォルダーを書き換えるため同時に実行しない。agy・grok・copilot はそれぞれ専用のフォルダーを更新する。
    /// </summary>
    internal static string GetUpdateLane(CliInfo cli) => cli.CommandName.ToLowerInvariant() switch
    {
        "agy" => "agy",
        "grok" => "grok",
        "copilot" => "copilot",
        _ => "npm"
    };

    public async Task<bool> UpdateCliAsync(CliInfo cli)
    {
        cli.IsBusy = true;
        cli.StatusMessage = "アップデート中...";
        Log($"[{cli.Name}] のアップデートを開始します");

        try
        {
            string command;
            string args;

            if (cli.CommandName == "agy")
            {
                var agyExe = await Task.Run(() => FindExecutable("agy")) ?? "agy";
                command = "cmd.exe";
                args = $"/c \"\"{agyExe}\" update\"";
            }
            else if (cli.CommandName == "grok")
            {
                command = "cmd.exe";
                args = "/c grok update";
            }
            else if (cli.CommandName == "copilot")
            {
                command = "cmd.exe";
                args = "/c copilot update";
            }
            else
            {
                command = "cmd.exe";
                args = $"/c npm install -g {cli.PackageName}@latest";
            }

            var result = await RunProcessAsync(command, args, cli.Name);
            if (result.ExitCode == 0)
            {
                Log($"[{cli.Name}] のアップデートが完了しました！");
                await CheckCliStatusAsync(cli);
                return true;
            }
            else
            {
                cli.StatusMessage = "アップデート失敗";
                Log($"[{cli.Name}] アップデート失敗 (終了コード: {result.ExitCode}): {result.Error}");
                return false;
            }
        }
        catch (Exception ex)
        {
            cli.StatusMessage = $"アップデート例外: {ex.Message}";
            Log($"[{cli.Name}] アップデート中に例外: {ex.Message}");
            return false;
        }
        finally
        {
            cli.IsBusy = false;
        }
    }

    private string? FindExecutable(string commandName)
    {
        // 1. 典型的なパスの直接チェック (高速: 数ミリ秒)
        var possiblePaths = new[]
        {
            Path.Combine(_agyBinPath, $"{commandName}.exe"),
            Path.Combine(_agyBinPath, $"{commandName}"),
            Path.Combine(_geminiBinPath, $"{commandName}.exe"),
            Path.Combine(_geminiBinPath, $"{commandName}"),
            Path.Combine(_npmGlobalPath, $"{commandName}.cmd"),
            Path.Combine(_npmGlobalPath, $"{commandName}.ps1"),
            Path.Combine(_npmGlobalPath, $"{commandName}"),
            Path.Combine(_localBinPath, $"{commandName}.exe"),
            Path.Combine(_localBinPath, $"{commandName}"),
            Path.Combine(_grokBinPath, $"{commandName}.exe"),
            Path.Combine(_grokBinPath, $"{commandName}")
        };

        foreach (var path in possiblePaths)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        // 2. PATHからの探索 (where.exe)
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "where.exe",
                Arguments = commandName,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                var stdout = p.StandardOutput.ReadToEnd();
                p.WaitForExit(1000);
                if (p.ExitCode == 0)
                {
                    var lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length > 0 && File.Exists(lines[0]))
                    {
                        return lines[0];
                    }
                }
            }
        }
        catch { }

        return null;
    }

    private async Task<string> GetInstalledVersionAsync(string exe, string commandName, string cliName)
    {
        try
        {
            IReadOnlyDictionary<string, string>? probeEnvironment = commandName.ToLowerInvariant() switch
            {
                "agy" => new Dictionary<string, string>
                {
                    ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true"
                },
                "grok" => new Dictionary<string, string>
                {
                    ["GROK_DISABLE_AUTOUPDATER"] = "1"
                },
                _ => null
            };
            var result = await RunProcessAsync(
                "cmd.exe",
                $"/c \"\"{exe}\" --version\"",
                cliName,
                BackgroundProbeTimeout,
                probeEnvironment);
            if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output))
            {
                var match = Regex.Match(result.Output, @"\d+\.\d+(\.\d+)?(-[a-zA-Z0-9.]+)?");
                if (match.Success)
                {
                    return match.Value;
                }
                return result.Output.Trim().Split('\n')[0];
            }
        }
        catch { }
        return "導入済";
    }

    private async Task<string> GetLatestVersionAsync(CliInfo cli)
    {
        if (cli.CommandName == "agy")
        {
            try
            {
                // 公式自動アップデータマニフェストから最新バージョンを取得
                var manifestUrl = "https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests/windows_amd64.json";
                using var response = await HttpClient.GetAsync(manifestUrl);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("version", out var verProp))
                    {
                        var ver = verProp.GetString();
                        if (!string.IsNullOrWhiteSpace(ver))
                        {
                            return ver.Trim();
                        }
                    }
                }
            }
            catch { }
            return "";
        }

        if (cli.CommandName == "grok")
        {
            return ""; // grok update で自己判定
        }

        // npm コマンドの起動 (1秒以上) を避け、レジストリへ直接問い合わせる。取得できない場合だけ npm で確認する。
        var latestFromRegistry = HasCustomNpmRegistry() ? null : await GetLatestFromNpmRegistryAsync(cli.PackageName);
        if (!string.IsNullOrEmpty(latestFromRegistry))
        {
            return latestFromRegistry;
        }

        try
        {
            var result = await RunProcessAsync(
                "cmd.exe",
                $"/c npm view {cli.PackageName} version",
                cli.Name,
                BackgroundProbeTimeout);
            if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output))
            {
                return result.Output.Trim();
            }
        }
        catch { }
        return "";
    }

    private static async Task<string?> GetLatestFromNpmRegistryAsync(string packageName)
    {
        try
        {
            return ParseLatestDistTag(await HttpClient.GetStringAsync(
                $"https://registry.npmjs.org/-/package/{packageName}/dist-tags"));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    internal static string? ParseLatestDistTag(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.String
                ? latest.GetString()?.Trim()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 社内ミラーなど別のレジストリを使う設定か。更新時の npm install と同じ取得先で最新版を判定するために確認する。
    /// </summary>
    private bool HasCustomNpmRegistry()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("npm_config_registry"))) return true;
        try
        {
            var npmrc = Path.Combine(_userProfile, ".npmrc");
            return File.Exists(npmrc) && File.ReadLines(npmrc).Any(line =>
                Regex.IsMatch(line, @"^\s*(@[^:=\s]+:)?registry\s*=", RegexOptions.IgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private bool CompareVersions(string installed, string latest)
    {
        if (string.IsNullOrWhiteSpace(installed) || string.IsNullOrWhiteSpace(latest))
            return false;

        var v1Match = Regex.Match(installed, @"^\d+(\.\d+)*");
        var v2Match = Regex.Match(latest, @"^\d+(\.\d+)*");

        if (v1Match.Success && v2Match.Success)
        {
            if (Version.TryParse(v1Match.Value, out var v1) && Version.TryParse(v2Match.Value, out var v2))
            {
                return v2 > v1;
            }
        }
        return false;
    }

    private async Task<(int ExitCode, string Output, string Error)> RunProcessAsync(
        string fileName,
        string args,
        string? prefix = null,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environmentVariables = null)
    {
        var tcs = new TaskCompletionSource<(int, string, string)>();

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (environmentVariables != null)
        {
            foreach (var pair in environmentVariables)
            {
                psi.Environment[pair.Key] = pair.Value;
            }
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stdoutClosed = new TaskCompletionSource();
        var stderrClosed = new TaskCompletionSource();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                stdout.AppendLine(e.Data);
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    Log(string.IsNullOrEmpty(prefix) ? e.Data : $"[{prefix}] {e.Data}");
                }
            }
            else
            {
                stdoutClosed.TrySetResult();
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                stderr.AppendLine(e.Data);
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    Log(string.IsNullOrEmpty(prefix) ? $"[stderr] {e.Data}" : $"[{prefix} stderr] {e.Data}");
                }
            }
            else
            {
                stderrClosed.TrySetResult();
            }
        };

        process.Exited += async (_, _) =>
        {
            var exitCode = process.ExitCode;
            // 終了通知は最後の出力より先に届くことがある。出力を取りこぼすとバージョンを読めないため、少しだけ待つ。
            await Task.WhenAny(Task.WhenAll(stdoutClosed.Task, stderrClosed.Task), Task.Delay(1000));
            tcs.TrySetResult((exitCode, stdout.ToString(), stderr.ToString()));
            process.Dispose();
        };

        if (!process.Start())
        {
            return (-1, "", "Failed to start process");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (!timeout.HasValue)
        {
            return await tcs.Task;
        }

        var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(timeout.Value));
        if (completedTask == tcs.Task)
        {
            return await tcs.Task;
        }

        var timeoutMessage = $"Timed out after {timeout.Value.TotalSeconds:F0} seconds";
        Log(string.IsNullOrEmpty(prefix)
            ? $"[timeout] {fileName}: {timeoutMessage}"
            : $"[{prefix}] {timeoutMessage}");

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // タイムアウト結果は返し、終了処理はOSに任せる。
        }

        return (-2, stdout.ToString(), timeoutMessage);
    }

    public static bool IsAntigravityAuthExists()
    {
        try
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var geminiDir = Path.Combine(userProfile, ".gemini");
            var oauthFile = Path.Combine(geminiDir, "oauth_creds.json");
            var accountsFile = Path.Combine(geminiDir, "google_accounts.json");
            var cliSettings = Path.Combine(geminiDir, "antigravity-cli", "settings.json");

            return File.Exists(oauthFile) || File.Exists(accountsFile) || File.Exists(cliSettings);
        }
        catch
        {
            return false;
        }
    }
}
