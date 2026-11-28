using System.Collections.Concurrent;
using System.IO;
using DogeDebugger.Core.Search;

namespace DogeDebugger.Core.Shortcuts;

public sealed class HotkeyFeedbackPlayer : IAsyncDisposable
{
    private sealed record Command(MemoryRecordHotkeyFeedback? Feedback, long Generation, TaskCompletionSource Completion);
    private readonly BlockingCollection<Command> _queue = new(32);
    private readonly Func<IHotkeyAudioOutput> _factory;
    private readonly object _sync = new();
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _worker;
    private bool _disposed;
    private long _generation;
    public HotkeyFeedbackPlayer(Func<IHotkeyAudioOutput>? factory = null) => _factory = factory ?? (() => new WindowsHotkeyAudioOutput());

    public Task PlayAsync(MemoryRecordHotkeyFeedback feedback) => Enqueue(feedback);
    public Task StopAsync() => Enqueue(null);
    private Task Enqueue(MemoryRecordHotkeyFeedback? feedback)
    {
        lock (_sync)
        {
            if (_disposed) return Task.FromException(new ObjectDisposedException(nameof(HotkeyFeedbackPlayer)));
            if (feedback is null)
            {
                Interlocked.Increment(ref _generation);
                while (_queue.TryTake(out var pending)) pending.Completion.TrySetResult();
                if (_worker is null) return Task.CompletedTask;
            }
            TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_queue.TryAdd(new(feedback, _generation, completion)))
                return Task.FromException(new InvalidOperationException("Hotkey audio queue is full."));
            if (_worker is null)
            {
                _worker = new Thread(Run) { IsBackground = true, Name = "Doge hotkey feedback" };
                _worker.SetApartmentState(ApartmentState.MTA);
                _worker.Start();
            }
            return completion.Task;
        }
    }
    private void Run()
    {
        IHotkeyAudioOutput? output = null;
        try
        {
            foreach (var command in _queue.GetConsumingEnumerable())
            {
                if (command.Generation != Volatile.Read(ref _generation)) { command.Completion.TrySetResult(); continue; }
                try
                {
                    if (command.Feedback is not { } feedback) output?.Stop();
                    else
                    {
                        output ??= _factory();
                        if (feedback.Speech is not null) output.Speak(feedback.ExpandedSpeech, feedback.Speech == "EN");
                        else
                        {
                            byte[] bytes = feedback.TableFile is { } file ? file.ReadBytes() : feedback.Sound switch
                            {
                                "Activate" => WaveAudio.CreateTone(true), "Deactivate" => WaveAudio.CreateTone(false),
                                _ => throw new FileNotFoundException($"Table sound not found: {feedback.Sound}.")
                            };
                            var wave = WaveAudio.Parse(bytes);
                            // Decoding may take time. Recheck the generation so
                            // closing a target cannot start stale audio afterward.
                            if (command.Generation == Volatile.Read(ref _generation)) output.PlayWave(wave);
                        }
                    }
                    command.Completion.TrySetResult();
                }
                catch (Exception exception) { command.Completion.TrySetException(exception); }
            }
        }
        finally
        {
            try { output?.Dispose(); _finished.TrySetResult(); }
            catch (Exception exception) { _finished.TrySetException(exception); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (!_disposed)
            {
                _disposed = true;
                Interlocked.Increment(ref _generation);
                _queue.CompleteAdding();
                if (_worker is null) _finished.TrySetResult();
            }
        }
        await _finished.Task.ConfigureAwait(false);
    }
}
