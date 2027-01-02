using System.Collections.Concurrent;

namespace SignalR.Orleans;

/// <summary>
/// Runs work when the silo or cluster client of this process starts to stop, while grains can still be called.
/// Disposing the services is too late for that, as the host does it after everything has stopped.
/// </summary>
internal sealed class ShutdownParticipant : ILifecycleParticipant<ISiloLifecycle>, ILifecycleParticipant<IClusterClientLifecycle>
{
	// stages stop from high to low: before the silo announces that it is shutting down and stops its streams
	private const int Stage = ServiceLifecycleStage.Active + 1;

	private readonly ConcurrentQueue<Func<CancellationToken, Task>> _callbacks = new();

	/// <summary>Adds work to run on stop. It has to handle its own errors.</summary>
	public void OnStop(Func<CancellationToken, Task> callback) => _callbacks.Enqueue(callback);

	public void Participate(ISiloLifecycle lifecycle) => Subscribe(lifecycle);

	public void Participate(IClusterClientLifecycle lifecycle) => Subscribe(lifecycle);

	private void Subscribe(ILifecycleObservable lifecycle) => lifecycle.Subscribe(
		observerName: nameof(ShutdownParticipant),
		stage: Stage,
		onStart: _ => Task.CompletedTask,
		onStop: ct => Task.WhenAll(_callbacks.Select(x => x(ct)))
	);
}
