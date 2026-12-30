using Sandbox.Diagnostics;
using System.Diagnostics;

namespace NetSim;

/// <summary>
/// Spends a little time in its spawn hook, like game code setting itself up, and counts its calls.
/// </summary>
public sealed class SlowSpawnHook : Component, Component.INetworkSpawn
{
	public int Calls;
	public double Ms;

	public void OnNetworkSpawn( Connection owner )
	{
		Calls++;
		var sw = Stopwatch.StartNew();
		while ( sw.Elapsed.TotalMilliseconds < 1 ) { }
		Ms += sw.Elapsed.TotalMilliseconds;
	}
}

/// <summary>
/// What the "Network" timing reports for network work.
/// </summary>
[TestClass]
public class NetworkTimingTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	static (GameObject Root, List<SlowSpawnHook> Hooks) Chain( int depth )
	{
		var root = new GameObject( true, "root" );
		var hooks = new List<SlowSpawnHook> { root.Components.Create<SlowSpawnHook>() };
		var parent = root;
		for ( var i = 0; i < depth; i++ )
		{
			var child = new GameObject( parent, true, $"child {i}" ) { NetworkMode = NetworkMode.Object };
			hooks.Add( child.Components.Create<SlowSpawnHook>() );
			parent = child;
		}
		return (root, hooks);
	}

	/// <summary>
	/// Spawning an object spawns its networked children inside it. Their time is part of the parent's spawn, so the
	/// Network timing counts it once, not once per level of nesting.
	/// </summary>
	[TestMethod]
	public void NestedNetworkSpawnCountsOnce()
	{
		using var sim = new NetSimulation();
		sim.Join();

		sim.As( sim.Host, () =>
		{
			Chain( 4 ).Root.NetworkSpawn(); // warm

			var (root, hooks) = Chain( 4 );
			var before = PerformanceStats.Timings.Network.CurrentMs;
			var calls = PerformanceStats.Timings.Network.CurrentCalls;
			var wall = Stopwatch.StartNew();
			root.NetworkSpawn();
			var wallMs = wall.Elapsed.TotalMilliseconds;
			var counted = PerformanceStats.Timings.Network.CurrentMs - before;

			Console.WriteLine( $"Network scopes {PerformanceStats.Timings.Network.CurrentCalls - calls}, counted {counted:F2} ms in {wallMs:F2} ms; spawn hook calls per level {string.Join( ",", hooks.Select( h => h.Calls ) )}" );
			Assert.IsTrue( PerformanceStats.Timings.Network.CurrentCalls - calls >= 5, "every level opens its own scope" );

			// The hooks run inside the scopes. The spawn as a whole can be held up outside them, by a collection or a busy machine.
			var hookMs = hooks.Sum( h => h.Ms );
			Assert.IsTrue( counted >= hookMs - 0.05, $"Network counted {counted:F2} ms for {hookMs:F2} ms of spawn hooks" );
			Assert.IsTrue( counted <= wallMs + 0.05, $"Network counted {counted:F2} ms for a {wallMs:F2} ms spawn" );
		} );

		sim.RunSeconds( 1 );
	}
}
