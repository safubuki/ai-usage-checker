using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using AIUsageChecker.Models;

namespace AIUsageChecker.Services;

/// <summary>
/// AIツールのフック (<see cref="AiStartHookInstaller"/> が設定する) が知らせる作業の開始を、同じPC内の名前付きパイプで受け取る。
/// 待つ間はCPUも通信も使わない。フックを設定していなければ何も届かず、一定間隔の自動更新だけで動く。
/// </summary>
internal sealed class AiStartSignalListener : IDisposable
{
    public const string DefaultPipeName = "AIUsageChecker.Activity";
    private const int MaxPayloadLength = 64;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly string _pipeName;
    private readonly Action<AiServiceType> _onStarted;
    private readonly CancellationTokenSource _cancellation = new();

    /// <param name="onStarted">知らせが届くたびに、バックグラウンドのスレッドから呼ぶ</param>
    public AiStartSignalListener(Action<AiServiceType> onStarted, string pipeName = DefaultPipeName)
    {
        _onStarted = onStarted;
        _pipeName = pipeName;
        _ = Task.Run(ListenAsync);
    }

    /// <summary>フックに登録したツール名から、対象のAIを求める。</summary>
    internal static AiServiceType? ParseTool(string payload) => payload.Trim() switch
    {
        "claude" => AiServiceType.Claude,
        "codex" => AiServiceType.GPT,
        "antigravity" => AiServiceType.Gemini,
        "grok" => AiServiceType.Grok,
        "copilot" => AiServiceType.Copilot,
        _ => null
    };

    private async Task ListenAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(_pipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to listen for AI start signals: {ex.Message}");
                await Task.Delay(RetryDelay);
                continue;
            }

            try
            {
                await server.WaitForConnectionAsync(_cancellation.Token);
                // 同時に届く知らせを取りこぼさないよう、読むのは任せてすぐ次を待つ。
                _ = ReadAsync(server);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // 待ち始める前に相手が閉じると失敗する。次の知らせを逃さないよう、間を空けずに待ち直す。
                server.Dispose();
            }
        }
    }

    private async Task ReadAsync(NamedPipeServerStream server)
    {
        await using (server)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
                timeout.CancelAfter(ReadTimeout);
                using var reader = new StreamReader(server);
                var buffer = new char[MaxPayloadLength];
                int length = await reader.ReadBlockAsync(buffer, timeout.Token);
                if (ParseTool(new string(buffer, 0, length)) is { } service) _onStarted(service);
            }
            catch (Exception ex)
            {
                // 知らせは更新を早めるための補助なので、読めなければ捨てる。
                System.Diagnostics.Debug.WriteLine($"Failed to read AI start signal: {ex.Message}");
            }
        }
    }

    public void Dispose() => _cancellation.Cancel();
}
