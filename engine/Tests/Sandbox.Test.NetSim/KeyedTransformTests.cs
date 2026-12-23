using Sandbox.Engine;
using Sandbox.Network;

namespace NetSim;

/// <summary>
/// Values for a new key arrive before the key itself when the packet that added it is lost.
/// </summary>
[TestClass]
public class KeyedTransformTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	[TestMethod]
	public void InvalidBodyPoseDoesNotReplacePreviousValue()
	{
		var transforms = new NetworkTransforms();
		var pose = new Transform( Vector3.Up );
		transforms.Set( 0, pose );
		transforms.Set( 0, pose.WithScale( float.NaN ) );
		transforms.Set( 1, pose.WithPosition( new Vector3( float.PositiveInfinity ) ) );
		Assert.AreEqual( 1, transforms.Entries.Count );
		Assert.AreEqual( pose, transforms.Get( 0 ) );
	}

	[TestMethod]
	public void ValidDeltaRecoversKeyRejectedDuringFullRefresh()
	{
		using var sim = new NetSimulation( new NetSimSettings() );
		sim.As( sim.Host, () =>
		{
			var initial = new NetworkTable<Transform>();
			initial.Set( 3, Transform.Zero.WithScale( float.NaN ) );

			var transforms = new NetworkTransforms();
			((INetworkProperty)transforms).Init( 1, null );
			var data = ByteStream.Create( 128 );
			((INetworkSerializer)initial).WriteAll( ref data );
			data.Position = 0;
			((INetworkSerializer)transforms).Read( ref data );
			data.Dispose();
			Assert.AreEqual( 0, transforms.Entries.Count );

			var delta = new DeltaSnapshot();
			delta.AddSerialized( "1.3.scale".FastHash(), GlobalContext.Current.TypeLibrary.ToBytes( new Vector3( 2 ) ) );
			((INetworkDeltaSnapshot)transforms).ReadSnapshot( 1, delta );
			Assert.AreEqual( Transform.Zero.WithScale( 2 ), transforms.Get( 3 ) );
		} );
	}

	[TestMethod]
	[DataRow( 0.0f )]
	[DataRow( 0.05f )]
	[DataRow( 0.1f )]
	[DataRow( 0.2f )]
	[DataRow( 0.4f )]
	public void NewKeySettlesWhenItsFirstPacketIsLost( float movingSeconds )
	{
		using var sim = new NetSimulation( new NetSimSettings { Link = new SimLinkSettings { LatencySeconds = 0.05f } } );

		var id = sim.As( sim.Host, () =>
		{
			var go = new GameObject( true, "ragdoll" );
			go.Components.Create<SimBodies>().Transforms.Set( 0, new Transform( Vector3.Zero ) );
			go.NetworkSpawn( null );
			return go.Id;
		} );

		var client = sim.Join();
		sim.RunSeconds( 1 );

		SimBodies Find( SimPeer peer ) => sim.As( peer, () => Game.ActiveScene.Directory.FindByGuid( id ).Components.Get<SimBodies>() );
		var host = Find( sim.Host );

		// Lose what the host sends the client for the next two frames
		var until = sim.Now + 2.5 * sim.FrameTime;
		sim.Transport.DownUntil = c => c.Owner == sim.Host && c.RemotePeer == client ? until : 0;

		var position = new Vector3( 100, 0, 0 );
		var frames = Math.Max( 1, (int)(movingSeconds * sim.Settings.FrameRate) );
		sim.Run( frames, i =>
		{
			position += new Vector3( 0, 10, 0 );
			sim.As( sim.Host, () => host.Transforms.Set( 1, new Transform( position ) ) );
		} );

		sim.RunSeconds( 3 );

		var seen = sim.As( client, () => Find( client ).Transforms.Get( 1 ) );
		Assert.AreEqual( position, seen.Position, $"moved for {movingSeconds}s" );
		Assert.AreEqual( Rotation.Identity, seen.Rotation );
		Assert.AreEqual( Vector3.One, seen.Scale );
	}
}
