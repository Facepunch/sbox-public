using System.Reflection;
using Sandbox.Internal;

namespace SceneTests.Components;

/// <summary>
/// A ragdoll another machine simulates (a proxy): its bodies follow the networked transforms, and its renderer's bones follow
/// its bodies, also after a refresh puts the bodies where the network has them.
/// </summary>
[TestClass]
public class ModelPhysicsProxyTests
{
	const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
	static Model HumanModel => Model.Load( "models/citizen_human/human.vmdl" );

	TypeLibrary _oldTypeLibrary;
	Scene _oldActiveScene;

	[TestInitialize]
	public void TestInitialize()
	{
		_oldTypeLibrary = Game.TypeLibrary;
		_oldActiveScene = Game.ActiveScene;
		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;
	}

	[TestCleanup]
	public void TestCleanup()
	{
		Game.TypeLibrary = _oldTypeLibrary;
		if ( Game.ActiveScene != _oldActiveScene ) Game.ActiveScene?.Destroy();
	}

	/// <summary>
	/// A refresh of a proxy ragdoll moves its bodies to the networked transforms and keeps their bone objects physics bones:
	/// its renderer's bones then follow the bodies. Setting the flags to <see cref="GameObjectFlags.Absolute"/> alone left the
	/// bones in the pose they had, so other players saw the ragdoll's body stand still while its bodies fell.
	/// </summary>
	[TestMethod]
	public void RefreshedProxyRagdollBonesFollowItsBodies()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( Game.TypeLibrary );
		clientAndHost.BecomeClient();

		var go = new GameObject( true, "ragdoll" );
		var renderer = go.Components.Create<SkinnedModelRenderer>();
		renderer.Model = HumanModel;
		var physics = go.Components.Create<ModelPhysics>();
		Assert.IsTrue( physics.Bodies.Count > 0, "the ragdoll has bodies" );
		Assert.IsTrue( physics.Bodies.All( b => b.Component.GameObject.Flags.Contains( GameObjectFlags.PhysicsBone ) ), "its bodies' objects are physics bones" );

		// Owned by the host from here: this machine only follows it
		go.NetworkSpawn( clientAndHost.Host );
		Assert.IsTrue( physics.IsProxy, "a proxy" );

		// The host's body transforms arrive and the proxy is refreshed with them: every body a metre up and turned
		var transforms = typeof( ModelPhysics ).GetProperty( "BodyTransforms", Any ).GetValue( physics );
		var set = transforms.GetType().GetMethod( "Set" );
		var lift = new Transform( Vector3.Up * 40, Rotation.FromRoll( 30 ) );
		var expected = new Transform[physics.Bodies.Count];
		for ( int i = 0; i < physics.Bodies.Count; i++ )
		{
			expected[i] = lift.ToWorld( physics.Bodies[i].Component.WorldTransform );
			set.Invoke( transforms, [i, expected[i]] );
		}

		typeof( ModelPhysics ).GetMethod( "OnRefresh", Any ).Invoke( physics, null );

		foreach ( var body in physics.Bodies )
		{
			var flags = body.Component.GameObject.Flags;
			Assert.IsTrue( flags.Contains( GameObjectFlags.PhysicsBone ), $"{body.Component.GameObject.Name} is still a physics bone after the refresh ({flags})" );
			Assert.IsTrue( flags.Contains( GameObjectFlags.Bone ), $"{body.Component.GameObject.Name} is still a bone after the refresh ({flags})" );
		}

		// The bodies there, the renderer's bones follow them (ModelPhysics.OnUpdate on a proxy) as the renderer animates
		for ( int i = 0; i < physics.Bodies.Count; i++ )
		{
			var body = physics.Bodies[i].Component.PhysicsBody;
			if ( body.IsValid() ) body.Transform = expected[i].WithScale( 1 );
		}

		typeof( ModelPhysics ).GetMethod( "UpdateProxyTransforms", Any ).Invoke( physics, null );
		renderer.SceneModel.Update( 0 );

		var followed = 0;
		for ( int i = 0; i < physics.Bodies.Count; i++ )
		{
			var (component, bone, _) = physics.Bodies[i];
			if ( !component.PhysicsBody.IsValid() ) continue;
			var drawn = renderer.SceneModel.GetBoneWorldTransform( bone ).Position;
			var at = component.PhysicsBody.GetLerpedTransform( Time.NowDouble ).Position;
			Assert.IsTrue( drawn.Distance( at ) < 0.5f, $"bone {bone} ({component.GameObject.Name}) is at {drawn}, its body at {at}" );
			followed++;
		}

		Assert.IsTrue( followed > 0, "bones were checked" );
	}

	/// <summary>
	/// A ragdoll this machine simulates: wherever its bodies are, its renderer's bones are posed there as it animates.
	/// </summary>
	[TestMethod]
	public void RagdollBonesFollowItsBodies()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var go = new GameObject( true, "ragdoll" );
		var renderer = go.Components.Create<SkinnedModelRenderer>();
		renderer.Model = HumanModel;
		var physics = go.Components.Create<ModelPhysics>();
		Assert.IsTrue( physics.Bodies.Count > 0, "the ragdoll has bodies" );

		// Each body a step further along than the one before, as if it had come apart falling
		for ( int i = 0; i < physics.Bodies.Count; i++ )
		{
			var rb = physics.Bodies[i].Component;
			rb.WorldTransform = rb.WorldTransform.WithPosition( rb.WorldPosition + new Vector3( 3 * i, -2 * i, 20 ) );
		}

		// The root body moves the ragdoll's object; the renderer's animation update takes its transform, then poses it
		typeof( ModelPhysics ).GetMethod( "PositionRendererBonesFromPhysics", Any ).Invoke( physics, null );
		renderer.SceneModel.Transform = renderer.WorldTransform;
		renderer.SceneModel.Update( 0 );

		foreach ( var (component, bone, _) in physics.Bodies )
		{
			var posed = renderer.SceneModel.GetBoneWorldTransform( bone ).Position;
			Assert.IsTrue( posed.Distance( component.WorldPosition ) < 0.5f, $"bone {bone} ({component.GameObject.Name}) is at {posed}, its body at {component.WorldPosition}" );
		}

		scene.Destroy();
	}
}
