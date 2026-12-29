using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Configuration;
using SignalR.Orleans.Core;
using SignalR.Orleans.Tests.AspnetSignalR;
using SignalR.Orleans.Tests.Models;
using System.Collections.Concurrent;
using System.Net;
using Xunit;

namespace SignalR.Orleans.Tests;

/// <summary>Stops an app which hosts hubs while the rest of the cluster keeps running, as a rolling deployment does.</summary>
public class ShutdownTests : IAsyncLifetime
{
	private const int PrimaryPort = 11211;
	private const int PrimaryGateway = 30100;
	private const int SubscriptionsPerHub = Constants.STREAM_SEND_REPLICAS + 1; // the client streams and the "all" stream

	/// <summary>More than the manager's own limit of 5s, and far less than the 30s an unanswered grain call takes.</summary>
	private const int GiveUpTimeout = 10_000;

	private readonly GrainCalls _calls = new();
	private readonly IHost _primary;

	public ShutdownTests()
	{
		_primary = CreateSilo(PrimaryPort, PrimaryGateway).Build();
	}

	public Task InitializeAsync() => _primary.StartAsync();

	public async Task DisposeAsync()
	{
		_calls.Release(); // the silo waits for its open calls
		await _primary.StopAsync().OrTimeout();
		_primary.Dispose();
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task StopHost_RemovesServer_FromCluster(bool isSilo)
	{
		await using var app = await StartApp(isSilo);
		await ConnectAndDisconnect(app);
		_calls.Clear();

		await app.Stop();

		Assert.Equal(1, _calls.CountOf(nameof(IServerDirectoryGrain.Unregister)));
		Assert.Equal(SubscriptionsPerHub, _calls.CountOf("UnregisterConsumer"));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task DisposeHost_AfterStop_DoesNotCallCluster(bool isSilo)
	{
		await using var app = await StartApp(isSilo);
		await ConnectAndDisconnect(app);
		await app.Stop();
		var outgoing = app.Services.GetRequiredService<OutgoingCalls>();
		outgoing.Clear();

		await app.DisposeAsync();

		Assert.Empty(outgoing);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task DisposeHost_WhenHubWasNeverUsed_DoesNotCallCluster(bool isSilo)
	{
		await using var app = await StartApp(isSilo);
		app.Services.GetRequiredService<HubLifetimeManager<MyHub>>();
		await app.Stop();
		var outgoing = app.Services.GetRequiredService<OutgoingCalls>();
		outgoing.Clear();

		await app.DisposeAsync();

		Assert.Empty(outgoing);
	}

	[Fact]
	public async Task StopHost_WithConnectionWhichDidNotDisconnect_KeepsServer_SoItsClientsExpire()
	{
		using var client = new TestClient();
		await using var app = await StartApp(isSilo: true);
		var manager = app.Services.GetRequiredService<HubLifetimeManager<MyHub>>();
		await manager.OnConnectedAsync(HubConnectionContextUtils.Create(client.Connection)).OrTimeout();

		await app.Stop();

		Assert.Equal(0, _calls.CountOf(nameof(IServerDirectoryGrain.Unregister)));
		Assert.Equal(SubscriptionsPerHub, _calls.CountOf("UnregisterConsumer"));
	}

	[Fact]
	public async Task StopHost_WhenClusterDoesNotAnswer_GivesUp()
	{
		await using var app = await StartApp(isSilo: false);
		await ConnectAndDisconnect(app);
		_calls.Blocked = nameof(IServerDirectoryGrain.Unregister);

		await app.Stop(GiveUpTimeout);
	}

	[Fact]
	public async Task DisposeHost_WhenHubWasFirstUsedDuringStop_DoesNotHang()
	{
		var app = await StartApp(isSilo: true, onStop: services =>
			services.GetRequiredService<HubLifetimeManager<MyHub>>().SendAllAsync("Hello", ["World"]));
		await app.Stop();

		await app.DisposeAsync(GiveUpTimeout);
	}

	[Fact]
	public async Task Connect_AfterServerLeftCluster_Throws()
	{
		using var client = new TestClient();
		Exception error = null;
		await using var app = await StartApp(isSilo: true, onStop: async services =>
		{
			var manager = services.GetRequiredService<HubLifetimeManager<MyHub>>();
			error = await Record.ExceptionAsync(() => manager.OnConnectedAsync(HubConnectionContextUtils.Create(client.Connection)));
		});
		await ConnectAndDisconnect(app);

		await app.Stop();

		Assert.IsType<InvalidOperationException>(error);
	}

	private static async Task ConnectAndDisconnect(App app)
	{
		using var client = new TestClient();
		var manager = app.Services.GetRequiredService<HubLifetimeManager<MyHub>>();
		var connection = HubConnectionContextUtils.Create(client.Connection);
		await manager.OnConnectedAsync(connection).OrTimeout();
		await manager.OnDisconnectedAsync(connection).OrTimeout();
	}

	private async Task<App> StartApp(bool isSilo, Func<IServiceProvider, Task> onStop = null)
	{
		var builder = isSilo
			? CreateSilo(PrimaryPort + 1, PrimaryGateway + 1)
			: new HostBuilder().UseOrleansClient(client => client
				.UseLocalhostClustering(PrimaryGateway)
				.UseSignalR()
			);

		var app = builder
			.ConfigureServices(services =>
			{
				services.AddSignalR().AddOrleans();
				if (onStop != null)
					services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(sp => new StopHook(() => onStop(sp)));
				services.AddSingleton<OutgoingCalls>();
				services.AddSingleton<IOutgoingGrainCallFilter>(sp => sp.GetRequiredService<OutgoingCalls>());
			})
			.Build();
		await app.StartAsync();
		return new(app);
	}

	private IHostBuilder CreateSilo(int siloPort, int gatewayPort)
		=> new HostBuilder().UseOrleans(silo => silo
			.UseLocalhostClustering(siloPort, gatewayPort, new IPEndPoint(IPAddress.Loopback, PrimaryPort))
			.Configure<EndpointOptions>(options => options.AdvertisedIPAddress = IPAddress.Loopback)
			.AddMemoryGrainStorage(Constants.PUBSUB_PROVIDER)
			.UseSignalR()
			.AddIncomingGrainCallFilter(_calls)
		);

	private sealed class App(IHost host) : IAsyncDisposable
	{
		public IServiceProvider Services => host.Services;

		public Task Stop(int timeout = 5000) => host.StopAsync().OrTimeout(timeout);

		public ValueTask DisposeAsync() => DisposeAsync(5000);

		public async ValueTask DisposeAsync(int timeout) => await ((IAsyncDisposable)host).DisposeAsync().AsTask().OrTimeout(timeout);
	}

	/// <summary>Runs right after the hub managers left the cluster, while the silo still works.</summary>
	private sealed class StopHook(Func<Task> onStop) : ILifecycleParticipant<ISiloLifecycle>
	{
		public void Participate(ISiloLifecycle lifecycle)
			=> lifecycle.Subscribe(nameof(StopHook), ServiceLifecycleStage.Active, _ => Task.CompletedTask, _ => onStop());
	}

	/// <summary>Records the calls which grains completed, on any silo.</summary>
	private sealed class GrainCalls : ConcurrentQueue<string>, IIncomingGrainCallFilter
	{
		private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

		/// <summary>Method which doesn't answer until <see cref="Release"/>.</summary>
		public string Blocked { get; set; }

		public void Release() => _released.TrySetResult();

		public int CountOf(string method) => this.Count(x => x == method);

		public async Task Invoke(IIncomingGrainCallContext context)
		{
			if (context.MethodName == Blocked)
				await _released.Task;
			await context.Invoke();
			Enqueue(context.MethodName);
		}
	}

	/// <summary>Records the calls which an app attempts.</summary>
	private sealed class OutgoingCalls : ConcurrentQueue<string>, IOutgoingGrainCallFilter
	{
		public Task Invoke(IOutgoingGrainCallContext context)
		{
			Enqueue($"{context.InterfaceName}.{context.MethodName}");
			return context.Invoke();
		}
	}
}
