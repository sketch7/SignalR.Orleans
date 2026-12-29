using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Concurrency;
using Orleans.Streams;
using SignalR.Orleans.Clients;
using Utils = SignalR.Orleans.Core.Utils;

namespace SignalR.Orleans;

public class OrleansHubLifetimeManager<THub> : HubLifetimeManager<THub>, IAsyncDisposable, ILifecycleParticipant<ISiloLifecycle>
	where THub : Hub
{
	/// <summary>How long leaving the cluster may take, as an unanswered grain call would otherwise hold up the shutdown.</summary>
	private static readonly TimeSpan LeaveTimeout = TimeSpan.FromSeconds(5);

	private Timer _timer;
	private readonly HubConnectionStore _connections = new();
	private readonly ILogger _logger;
	private readonly IClusterClient _clusterClient;
	private readonly Guid _serverId;
	private volatile IStreamProvider _streamProvider;
	private IAsyncStream<AllMessage> _allStream;
	private readonly string _hubName;
	private readonly SemaphoreSlim _streamSetupLock = new(1);
	private StreamReplicaContainer<ClientMessage> _serverStreamsReplicaContainer;
	private volatile bool _disposed;
	private int _hasLeftCluster;

	public OrleansHubLifetimeManager(
		ILogger<OrleansHubLifetimeManager<THub>> logger,
		IClusterClient clusterClient
	)
	{
		var hubType = typeof(THub).BaseType?.GenericTypeArguments.FirstOrDefault() ?? typeof(THub);
		_hubName = hubType.IsInterface && hubType.Name.StartsWith('I')
			? hubType.Name[1..]
			: hubType.Name;
		_serverId = Guid.NewGuid(); // todo: include machine name
		_logger = logger;
		_clusterClient = clusterClient;
	}

	public void Participate(ISiloLifecycle lifecycle) => lifecycle.Subscribe(
		observerName: nameof(OrleansHubLifetimeManager<>),
		stage: ServiceLifecycleStage.Active,
		onStart: async cts => await Task.Run(EnsureStreamSetup, cts));

	private async void HeartbeatTick()
	{
		try
		{
			await HeartbeatCheck();
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Heartbeat failed for Orleans HubLifetimeManager {hubName} (serverId: {serverId})", _hubName, _serverId);
		}
	}

	private Task HeartbeatCheck()
	{
		var client = _clusterClient.GetServerDirectoryGrain();
		return client.Heartbeat(_serverId);
	}

	private async Task EnsureStreamSetup()
	{
		if (_streamProvider != null || _disposed)
			return;

		var lockTaken = false;
		try
		{
			await _streamSetupLock.WaitAsync();
			lockTaken = true;

			if (_streamProvider != null || _disposed)
				return;
			await SetupStreams();
		}
		catch (ObjectDisposedException) when (_disposed)
		{
			// Dispose raced with initialization.
		}
		finally
		{
			if (lockTaken)
			{
				try
				{
					_streamSetupLock.Release();
				}
				catch (ObjectDisposedException) when (_disposed)
				{
					// Dispose raced with initialization; the semaphore was disposed while we held it.
				}
			}
		}
	}

	private async Task SetupStreams()
	{
		_logger.LogInformation("Initializing: Orleans HubLifetimeManager {hubName} (serverId: {serverId})...", _hubName, _serverId);

		var streamProvider = _clusterClient.GetStreamProvider(Constants.STREAM_PROVIDER);
		var serverStreamsReplicaContainer = new StreamReplicaContainer<ClientMessage>(streamProvider, _serverId, Constants.SERVERS_STREAM, Constants.STREAM_SEND_REPLICAS);
		var allStream = streamProvider.GetStream<AllMessage>(StreamId.Create(Utils.BuildStreamHubName(_hubName), Constants.ALL_STREAM_ID));

		try
		{
			var subscribeTasks = new List<Task>
			{
				allStream.SubscribeAsync((msg, _) => ProcessAllMessage(msg)),
				serverStreamsReplicaContainer.SubscribeAsync((msg, _) => ProcessServerMessage(msg))
			};

			await Task.WhenAll(subscribeTasks);

			_serverStreamsReplicaContainer = serverStreamsReplicaContainer;
			_allStream = allStream;
			_timer = new Timer(_ => HeartbeatTick(), null, TimeSpan.Zero, TimeSpan.FromMinutes(Constants.HEARTBEAT_PULSE_IN_MINUTES));

			// Assigned last: acts as the readiness gate for EnsureStreamSetup and the Send* paths,
			// preventing other threads from observing partially-initialized streams.
			_streamProvider = streamProvider;

			// Null when the client's builder didn't use UseSignalR; disposing then does the work.
			_clusterClient.ServiceProvider.GetService<ShutdownParticipant>()?.OnStop(LeaveCluster);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Initialization failed: An error has occurred while initializing Orleans HubLifetimeManager {hubName} (serverId: {serverId})", _hubName, _serverId);

			// Best-effort cleanup so partially-established subscriptions don't leak before a retry.
			await TryUnsubscribe(allStream);
			await TryUnsubscribe(serverStreamsReplicaContainer);

			throw;
		}

		_logger.LogInformation("Initialized complete: Orleans HubLifetimeManager {hubName} (serverId: {serverId})", _hubName, _serverId);
	}

	private async Task TryUnsubscribe(IAsyncStream<AllMessage> stream)
	{
		try
		{
			await stream.UnsubscribeAllSubscriptionHandlers();
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Failed to clean up stream subscriptions for {hubName} (serverId: {serverId})", _hubName, _serverId);
		}
	}

	private async Task TryUnsubscribe(StreamReplicaContainer<ClientMessage> container)
	{
		try
		{
			var handles = await container.GetAllSubscriptionHandles();
			await Task.WhenAll(handles.Select(h => h.UnsubscribeAsync()));
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Failed to clean up replica stream subscriptions for {hubName} (serverId: {serverId})", _hubName, _serverId);
		}
	}

	private Task ProcessAllMessage(AllMessage message)
	{
		var allTasks = new List<Task>(_connections.Count);
		var payload = message.Payload;

		foreach (var connection in _connections)
		{
			if (connection.ConnectionAborted.IsCancellationRequested)
				continue;

			if (message.ExcludedIds == null || !message.ExcludedIds.Contains(connection.ConnectionId))
				allTasks.Add(SendLocal(connection, payload));
		}
		return Task.WhenAll(allTasks);
	}

	private Task ProcessServerMessage(ClientMessage message)
	{
		var connection = _connections[message.ConnectionId];
		if (connection == null)
		{
			_logger.LogWarning("Connection {connectionId} not found when sending {hubName}.{targetMethod} (serverId: {serverId})",
				message.ConnectionId, _hubName, message.Payload.Target, _serverId);
			return Task.CompletedTask;
		}

		return SendLocal(connection, message.Payload);
	}

	public override async Task OnConnectedAsync(HubConnectionContext connection)
	{
		await EnsureStreamSetup();

		try
		{
			_connections.Add(connection);

			// Checked after adding it: LeaveCluster sets this before it looks for connections, so one of the two sees the other.
			if (Volatile.Read(ref _hasLeftCluster) == 1)
				throw new InvalidOperationException($"Hub '{_hubName}' no longer accepts connections, as its server is stopping.");

			var client = _clusterClient.GetClientGrain(_hubName, connection.ConnectionId);
			await client.OnConnect(_serverId);

			_logger.LogInformation("Connected {connectionId} on hub {hubName} with userId {userId} (serverId: {serverId})",
				connection.ConnectionId, _hubName, connection.UserIdentifier, _serverId);

			if (connection.User.Identity?.IsAuthenticated is true)
			{
				var user = _clusterClient.GetUserGrain(_hubName, connection.UserIdentifier);
				await user.Add(connection.ConnectionId);
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "An error has occurred 'OnConnectedAsync' while adding connection {connectionId} on hub {hubName} with userId {userId} (serverId: {serverId})",
				connection.ConnectionId, _hubName, connection.UserIdentifier, _serverId);
			_connections.Remove(connection);
			throw;
		}
	}

	public override async Task OnDisconnectedAsync(HubConnectionContext connection)
	{
		try
		{
			_logger.LogInformation("Disconnection {connectionId} on hub {hubName} with userId {userId} (serverId: {serverId})",
				connection.ConnectionId, _hubName, connection.UserIdentifier, _serverId);
			var client = _clusterClient.GetClientGrain(_hubName, connection.ConnectionId);
			await client.OnDisconnect(ClientDisconnectReasons.HubDisconnect);
		}
		finally
		{
			_connections.Remove(connection);
		}
	}

	public override async Task SendAllAsync(string methodName, object[] args, CancellationToken cancellationToken = default)
	{
		await EnsureStreamSetup();
		var message = new InvocationMessage(methodName, args);
		await _allStream.OnNextAsync(new() { Payload = message });
	}

	public override async Task SendAllExceptAsync(string methodName, object[] args, IReadOnlyList<string> excludedConnectionIds,
		CancellationToken cancellationToken = default)
	{
		await EnsureStreamSetup();
		var message = new InvocationMessage(methodName, args);
		await _allStream.OnNextAsync(new() { Payload = message, ExcludedIds = excludedConnectionIds });
	}

	public override Task SendConnectionAsync(string connectionId, string methodName, object[] args,
		CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(connectionId)) throw new ArgumentNullException(nameof(connectionId));
		if (string.IsNullOrWhiteSpace(methodName)) throw new ArgumentNullException(nameof(methodName));

		var message = new InvocationMessage(methodName, args);

		var connection = _connections[connectionId];
		if (connection != null)
			return SendLocal(connection, message);

		return SendExternal(connectionId, message);
	}

	public override Task SendConnectionsAsync(IReadOnlyList<string> connectionIds, string methodName, object[] args,
		CancellationToken cancellationToken = default)
	{
		var tasks = connectionIds.Select(c => SendConnectionAsync(c, methodName, args, cancellationToken));
		return Task.WhenAll(tasks);
	}

	public override Task SendGroupAsync(string groupName, string methodName, object[] args,
		CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(groupName)) throw new ArgumentNullException(nameof(groupName));
		if (string.IsNullOrWhiteSpace(methodName)) throw new ArgumentNullException(nameof(methodName));

		var group = _clusterClient.GetGroupGrain(_hubName, groupName);
		return group.Send(methodName, args);
	}

	public override Task SendGroupsAsync(IReadOnlyList<string> groupNames, string methodName, object[] args,
		CancellationToken cancellationToken = default)
	{
		var tasks = groupNames.Select(g => SendGroupAsync(g, methodName, args, cancellationToken));
		return Task.WhenAll(tasks);
	}

	public override Task SendGroupExceptAsync(string groupName, string methodName, object[] args, IReadOnlyList<string> excludedConnectionIds,
		CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(groupName)) throw new ArgumentNullException(nameof(groupName));
		if (string.IsNullOrWhiteSpace(methodName)) throw new ArgumentNullException(nameof(methodName));

		var group = _clusterClient.GetGroupGrain(_hubName, groupName);
		return group.SendExcept(methodName, args, excludedConnectionIds);
	}

	public override Task SendUserAsync(string userId, string methodName, object[] args,
		CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(userId)) throw new ArgumentNullException(nameof(userId));
		if (string.IsNullOrWhiteSpace(methodName)) throw new ArgumentNullException(nameof(methodName));

		var user = _clusterClient.GetUserGrain(_hubName, userId);
		return user.Send(methodName, args);
	}

	public override Task SendUsersAsync(IReadOnlyList<string> userIds, string methodName, object[] args,
		CancellationToken cancellationToken = default)
	{
		var tasks = userIds.Select(u => SendUserAsync(u, methodName, args, cancellationToken));
		return Task.WhenAll(tasks);
	}

	public override Task AddToGroupAsync(string connectionId, string groupName,
		CancellationToken cancellationToken = default)
	{
		var group = _clusterClient.GetGroupGrain(_hubName, groupName);
		return group.Add(connectionId);
	}

	public override Task RemoveFromGroupAsync(string connectionId, string groupName,
		CancellationToken cancellationToken = default)
	{
		var group = _clusterClient.GetGroupGrain(_hubName, groupName);
		return group.Remove(connectionId);
	}

	private Task SendLocal(HubConnectionContext connection, HubInvocationMessage hubMessage)
	{
		_logger.LogDebug("Sending local message to connection {connectionId} on hub {hubName} (serverId: {serverId})",
			connection.ConnectionId, _hubName, _serverId);
		return connection.WriteAsync(hubMessage).AsTask();
	}

	private Task SendExternal(string connectionId, InvocationMessage hubMessage)
	{
		var client = _clusterClient.GetClientGrain(_hubName, connectionId);
		return client.Send(hubMessage.AsImmutable());
	}

	/// <summary>
	/// Stops the heartbeat and removes the streams and the server from the cluster. Runs once: when the silo or client stops, or else on dispose.
	/// </summary>
	private async Task LeaveCluster(CancellationToken cancellationToken)
	{
		if (_streamProvider == null || Interlocked.Exchange(ref _hasLeftCluster, 1) == 1)
			return;

		// Stop heartbeats first so the server is not re-registered while tearing down.
		await _timer.DisposeAsync();

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(LeaveTimeout);
		try
		{
			await Task.WhenAll(
				Unsubscribe(_serverStreamsReplicaContainer.GetAllSubscriptionHandles()),
				Unsubscribe(_allStream.GetAllSubscriptionHandles()),
				UnregisterServer()
			).WaitAsync(timeout.Token);
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Error while removing Orleans HubLifetimeManager {hubName} from the cluster (serverId: {serverId})", _hubName, _serverId);
		}
	}

	private static async Task Unsubscribe<T>(Task<IList<StreamSubscriptionHandle<T>>> subscriptions)
		=> await Task.WhenAll((await subscriptions).Select(s => s.UnsubscribeAsync()));

	private Task UnregisterServer()
		// With connections left, the server has to expire in the directory instead, as that is what cleans up their client grains.
		=> _connections.Count > 0
			? Task.CompletedTask
			: _clusterClient.GetServerDirectoryGrain().Unregister(_serverId);

	public async ValueTask DisposeAsync()
	{
		if (_disposed)
			return;
		_disposed = true;

		GC.SuppressFinalize(this);

		await LeaveCluster(CancellationToken.None);
		_streamSetupLock.Dispose();
	}
}
