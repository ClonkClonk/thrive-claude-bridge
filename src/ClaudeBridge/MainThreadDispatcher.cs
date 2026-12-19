namespace ClaudeBridge;

using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Godot;

/// <summary>
///   Runs work on Godot's main thread. Game state (ECS, scene tree) must only be touched there,
///   while HTTP requests arrive on background threads.
/// </summary>
public sealed class MainThreadDispatcher : IDisposable
{
    private readonly SceneTree sceneTree;
    private readonly ConcurrentQueue<Action> queue = new();
    private bool disposed;

    public MainThreadDispatcher(SceneTree sceneTree)
    {
        this.sceneTree = sceneTree;

        // ProcessFrame fires every frame, also while the game is paused, so requests are answered then too
        sceneTree.ProcessFrame += RunQueued;
    }

    public Task<T> Run<T>(Func<T> work, TimeSpan timeout)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.Enqueue(() =>
        {
            try
            {
                completion.TrySetResult(work());
            }
            catch (Exception e)
            {
                completion.TrySetException(e);
            }
        });

        return completion.Task.WaitAsync(timeout);
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        sceneTree.ProcessFrame -= RunQueued;
    }

    private void RunQueued()
    {
        // Limit work per frame so a burst of requests can't stall the game
        for (int i = 0; i < 16 && queue.TryDequeue(out var action); ++i)
            action();
    }
}
