using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIUsageChecker.Services;

/// <summary>
/// 作業の開始をこのアプリへ知らせるフックを、各AIツールの設定に足す・取り除く。
/// 触るのはこのアプリの項目だけで、利用者やほかのアプリが登録したフックは残す。書き換える前の内容は控えに残す。
/// </summary>
public sealed class AiStartHookInstaller
{
    private const string OwnName = "ai-usage-checker";
    private const string FolderName = ".ai-usage-checker";
    private const string ScriptName = "notify-start.ps1";
    private const string BackupSuffix = ".ai-usage-checker-backup";
    private const int TimeoutSeconds = 10;

    private enum HookFormat
    {
        /// <summary>hooks.イベント名[].hooks[] (Claude Code / Codex / Grok)</summary>
        Grouped,
        /// <summary>フックの名前.イベント名[] (Antigravity)</summary>
        Named,
        /// <summary>hooks.イベント名[] (GitHub Copilot)</summary>
        Copilot
    }

    /// <param name="Folders">どれかがあれば、そのツールを導入済みとみなすフォルダー</param>
    /// <param name="IsOwnFile">このアプリ専用のファイルか。取り除く時はファイルごと消す</param>
    private sealed record HookTarget(string Tool, string DisplayName, string[] Folders, string File, string Event, HookFormat Format, bool IsOwnFile);

    private static readonly HookTarget[] Targets =
    [
        new("claude", "Claude", [".claude"], ".claude/settings.json", "UserPromptSubmit", HookFormat.Grouped, false),
        new("codex", "Codex", [".codex"], ".codex/hooks.json", "UserPromptSubmit", HookFormat.Grouped, false),
        // 指示を送った時のフックがないため、AIが応答を作るたびに動くフックを使う。
        new("antigravity", "Antigravity", [".gemini/config", ".gemini/antigravity", ".gemini/antigravity-cli", ".gemini/antigravity-ide"],
            ".gemini/config/hooks.json", "PreInvocation", HookFormat.Named, false),
        new("grok", "Grok", [".grok"], $".grok/hooks/{OwnName}.json", "UserPromptSubmit", HookFormat.Grouped, true),
        new("copilot", "Copilot", [".copilot"], $".copilot/hooks/{OwnName}.json", "userPromptSubmitted", HookFormat.Copilot, true)
    ];

    // AIの動作には影響を与えない: 送るのはツール名だけで、失敗しても必ず {} を返して正常終了する。
    internal const string Script = """
        # AI Usage Checker: tells the running app that an AI tool has started working.
        # Sends only the tool name. The prompt passed by the tool is discarded, and the AI's behavior never changes.
        # Written by the app. Turn it off in the app's settings to remove it.
        param([string]$Tool = '')
        $ErrorActionPreference = 'SilentlyContinue'
        $pipeName = 'AIUsageChecker.Activity'
        try {
            if ([Console]::IsInputRedirected) { [Console]::OpenStandardInput().CopyTo([System.IO.Stream]::Null) }
            if ([System.IO.Directory]::GetFiles('\\.\pipe\') -contains ('\\.\pipe\' + $pipeName)) {
                $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', $pipeName, [System.IO.Pipes.PipeDirection]::Out)
                $pipe.Connect(400)
                $bytes = [System.Text.Encoding]::UTF8.GetBytes($Tool)
                $pipe.Write($bytes, 0, $bytes.Length)
                $pipe.Dispose()
            }
        } catch { }
        Write-Output '{}'
        exit 0
        """;

    private readonly string _home;

    public AiStartHookInstaller() : this(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
    {
    }

    internal AiStartHookInstaller(string home) => _home = home;

    private string ScriptPath => Path.Combine(_home, FolderName, ScriptName);

    /// <summary>フックを設定済みのツール名。読めない設定は未設定とみなす</summary>
    public IReadOnlyList<string> GetInstalledTools()
    {
        if (!File.Exists(ScriptPath)) return [];
        return Targets.Where(target =>
        {
            try
            {
                return File.Exists(GetPath(target)) && FindOwnHandlers(Parse(File.ReadAllText(GetPath(target)))).Any();
            }
            catch (Exception ex) when (IsFileProblem(ex))
            {
                return false;
            }
        }).Select(x => x.DisplayName).ToList();
    }

    /// <summary>導入済みのツールすべてにフックを足す。設定済みなら何も書き換えない。</summary>
    /// <returns>設定できなかったツール名</returns>
    public IReadOnlyList<string> Install()
    {
        try
        {
            WriteScript();
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            return Targets.Where(IsToolPresent).Select(x => x.DisplayName).ToList();
        }
        return ForEachTarget(Targets.Where(IsToolPresent), Add);
    }

    /// <summary>このアプリのフックだけを取り除く。</summary>
    /// <returns>取り除けなかったツール名</returns>
    public IReadOnlyList<string> Uninstall()
    {
        var failed = ForEachTarget(Targets.Where(x => File.Exists(GetPath(x))), Remove);
        // 設定に残ったフックが、存在しないスクリプトを呼び続けないようにする。
        if (failed.Count > 0) return failed;
        try
        {
            if (File.Exists(ScriptPath)) File.Delete(ScriptPath);
            var folder = Path.GetDirectoryName(ScriptPath)!;
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            System.Diagnostics.Debug.WriteLine($"Failed to delete hook script: {ex.Message}");
        }
        return failed;
    }

    private void WriteScript()
    {
        if (File.Exists(ScriptPath) && File.ReadAllText(ScriptPath) == Script) return;
        Directory.CreateDirectory(Path.GetDirectoryName(ScriptPath)!);
        File.WriteAllText(ScriptPath, Script);
    }

    private static List<string> ForEachTarget(IEnumerable<HookTarget> targets, Action<HookTarget> action)
    {
        var failed = new List<string>();
        foreach (var target in targets)
        {
            // 1つのツールの設定が壊れていても、ほかのツールは続ける。壊れた設定には書き込まない。
            try { action(target); }
            catch (Exception ex) when (IsFileProblem(ex))
            {
                failed.Add(target.DisplayName);
                System.Diagnostics.Debug.WriteLine($"Failed to update {target.DisplayName} hooks: {ex.Message}");
            }
        }
        return failed;
    }

    private void Add(HookTarget target)
    {
        var path = GetPath(target);
        string? original = File.Exists(path) ? File.ReadAllText(path) : null;
        var root = Parse(original);
        string command = BuildCommand(target.Tool);
        // 同じ内容で設定済みなら書き換えない。Codexは内容や順番が変わると、承認をやり直す必要があるため。
        var existing = FindOwnHandlers(root).ToList();
        if (existing.Count == 1 && (string?)existing[0]["command"] == command) return;
        RemoveOwnHandlers(root);

        JsonNode handler = target.Format == HookFormat.Copilot
            ? new JsonObject { ["type"] = "command", ["powershell"] = command, ["command"] = command, ["timeoutSec"] = TimeoutSeconds }
            : new JsonObject { ["type"] = "command", ["command"] = command, ["timeout"] = TimeoutSeconds };
        if (target.Format == HookFormat.Copilot) root["version"] = 1;
        var parent = GetOrAdd(root, target.Format == HookFormat.Named ? OwnName : "hooks", new JsonObject());
        if (target.Format == HookFormat.Named) parent["enabled"] = true;
        // ほかのフックの順番を変えないよう、必ず最後に足す。
        GetOrAdd(parent, target.Event, new JsonArray()).Add(
            target.Format == HookFormat.Grouped ? new JsonObject { ["hooks"] = new JsonArray(handler) } : handler);
        Write(path, original, root);
    }

    private void Remove(HookTarget target)
    {
        var path = GetPath(target);
        if (target.IsOwnFile)
        {
            File.Delete(path);
            return;
        }
        string original = File.ReadAllText(path);
        var root = Parse(original);
        if (!RemoveOwnHandlers(root)) return;
        if (root.Count == 0) File.Delete(path);
        else Write(path, original, root);
    }

    private static T GetOrAdd<T>(JsonObject parent, string name, T empty) where T : JsonNode
    {
        if (parent[name] is null) parent[name] = empty;
        return parent[name] as T ?? throw new InvalidDataException($"{name} が想定外の形式です");
    }

    private static IEnumerable<JsonObject> FindOwnHandlers(JsonNode? node) => node switch
    {
        JsonObject handler when handler["command"] is JsonValue value && value.TryGetValue(out string? command) &&
            command.Contains(FolderName, StringComparison.OrdinalIgnoreCase) && command.Contains(ScriptName, StringComparison.OrdinalIgnoreCase) => [handler],
        JsonObject parent => parent.SelectMany(x => FindOwnHandlers(x.Value)),
        JsonArray array => array.SelectMany(FindOwnHandlers),
        _ => []
    };

    /// <summary>このアプリのフックを消し、それによって空になった入れ物だけを片付ける。</summary>
    private static bool RemoveOwnHandlers(JsonObject root)
    {
        var handlers = FindOwnHandlers(root).ToList();
        foreach (var handler in handlers)
        {
            JsonNode node = handler;
            while (node.Parent is { } parent)
            {
                if (parent is JsonArray array) array.Remove(node);
                else ((JsonObject)parent).Remove(node.GetPropertyName());
                bool isEmpty = parent is JsonArray { Count: 0 } or JsonObject { Count: 0 } ||
                    parent is JsonObject named && named.Parent == root && named.GetPropertyName() == OwnName && named.All(x => x.Key == "enabled");
                if (!isEmpty) break;
                node = parent;
            }
        }
        return handlers.Count > 0;
    }

    private bool IsToolPresent(HookTarget target) => target.Folders.Any(x => Directory.Exists(Path.Combine(_home, x)));

    private string GetPath(HookTarget target)
    {
        var path = Path.GetFullPath(Path.Combine(_home, target.File));
        // 設定を別の場所で管理している場合に、リンクを実ファイルで置き換えないようにする。
        return File.Exists(path) ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path : path;
    }

    private string BuildCommand(string tool)
    {
        // Claude Code は Git Bash 経由で実行するため、パスは / 区切りにする。
        string script = ScriptPath.Replace('\\', '/');
        // Antigravity は引用符付きのパスを受け付けないため、空白を含む場合は hooks.json からの相対パスにする。
        script = tool != "antigravity" ? $"\"{script}\"" : script.Any(char.IsWhiteSpace) ? $"../../{FolderName}/{ScriptName}" : script;
        return $"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {script} -Tool {tool}";
    }

    private static JsonObject Parse(string? text) => string.IsNullOrWhiteSpace(text)
        ? new JsonObject()
        : JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("設定がJSONオブジェクトではありません");

    private static void Write(string path, string? original, JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (original != null) File.WriteAllText(path + BackupSuffix, original);
        string text = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            NewLine = original?.Contains('\n') == true && !original.Contains("\r\n") ? "\n" : "\r\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        if (original?.EndsWith('\n') == true) text += original.EndsWith("\r\n") ? "\r\n" : "\n";
        // 途中で失敗しても元の設定を壊さないよう、別のファイルに書いてから置き換える。
        string temp = path + ".ai-usage-checker-tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    // ArgumentException は、同じ名前の項目が重複したJSONで起きる。
    private static bool IsFileProblem(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException;
}
