using Sandbox.Diagnostics;

namespace SceneTests.Core;

/// <summary>
/// Component that moves its object to a target position from inside a fixed update,
/// so tests can exercise the fixed-update transform path (where interpolation would
/// normally kick in).
/// </summary>
public class FixedStepMover : Component, Sandbox.Internal.IFixedUpdateSubscriber
{
	public Vector3 Target;
	public int Moves;

	protected override void OnFixedUpdate()
	{
		if ( Moves > 0 )
			return;

		Moves++;
		WorldPosition = Target;
	}
}

/// <summary>
/// Component that turns its object by a tiny yaw every fixed update.
/// </summary>
public class FixedStepRotator : Component, Sandbox.Internal.IFixedUpdateSubscriber
{
	public float YawPerStep;
	public int Steps;

	protected override void OnFixedUpdate()
	{
		Steps++;
		LocalRotation *= Rotation.FromYaw( YawPerStep );
	}
}

/// <summary>
/// Pins GameTransform behavior not covered by the transform math tests: the
/// OnTransformChanged callback and its propagation, the Absolute flag, the
/// default-transform coercion, interpolation state and the proxy escape hatch.
/// </summary>
[TestClass]
[DoNotParallelize]
public class TransformCoverageTest : SceneTest
{
	/// <summary>
	/// OnTransformChanged fires when the transform actually changes and is skipped
	/// when the transform is set to its current value.
	/// </summary>
	[TestMethod]
	public void TransformChangedFiresOnRealChanges()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();

		var changes = 0;
		go.Transform.OnTransformChanged += () => changes++;

		go.WorldPosition = new Vector3( 10, 0, 0 );
		Assert.AreEqual( 1, changes );

		// Setting the exact same position must not re-fire the callback
		go.WorldPosition = new Vector3( 10, 0, 0 );
		Assert.AreEqual( 1, changes );

		go.WorldRotation = Rotation.FromYaw( 90 );
		Assert.AreEqual( 2, changes );

		scene.Destroy();
	}

	/// <summary>
	/// Moving a parent notifies the children's OnTransformChanged too - their world
	/// transform changed even though their local transform didn't.
	/// </summary>
	[TestMethod]
	public void TransformChangedPropagatesToChildren()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var parent = scene.CreateObject();
		var child = new GameObject( parent );
		child.LocalPosition = new Vector3( 1, 0, 0 );

		var childChanges = 0;
		child.Transform.OnTransformChanged += () => childChanges++;

		parent.WorldPosition = new Vector3( 0, 0, 50 );

		Assert.AreEqual( 1, childChanges );
		Assert.IsTrue( child.WorldPosition.AlmostEqual( new Vector3( 1, 0, 50 ) ) );

		scene.Destroy();
	}

	/// <summary>
	/// An object flagged Absolute ignores its parent's transform completely: its world
	/// transform is its local transform, and parent moves neither move it nor fire its
	/// transform-changed callback.
	/// </summary>
	[TestMethod]
	public void AbsoluteFlagIgnoresParent()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var parent = scene.CreateObject();
		parent.WorldPosition = new Vector3( 100, 0, 0 );

		var child = new GameObject( parent );
		child.Flags |= GameObjectFlags.Absolute;
		child.WorldPosition = new Vector3( 5, 0, 0 );

		Assert.IsTrue( child.WorldPosition.AlmostEqual( new Vector3( 5, 0, 0 ) ) );
		Assert.IsTrue( child.LocalPosition.AlmostEqual( new Vector3( 5, 0, 0 ) ) );

		var childChanges = 0;
		child.Transform.OnTransformChanged += () => childChanges++;

		parent.WorldPosition = new Vector3( 200, 0, 0 );

		Assert.AreEqual( 0, childChanges );
		Assert.IsTrue( child.WorldPosition.AlmostEqual( new Vector3( 5, 0, 0 ) ) );

		scene.Destroy();
	}

	/// <summary>
	/// Assigning a default Transform (all zero, including scale) is coerced to
	/// Transform.Zero, which has identity rotation and scale one - objects can't end
	/// up invisible with a zero scale by accident.
	/// </summary>
	[TestMethod]
	public void DefaultTransformIsCoercedToZero()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.LocalPosition = new Vector3( 1, 2, 3 );

		go.LocalTransform = default;

		Assert.AreEqual( Transform.Zero, go.LocalTransform );
		Assert.IsTrue( go.LocalScale.AlmostEqual( new Vector3( 1, 1, 1 ) ) );

		scene.Destroy();
	}

	[TestMethod]
	public void ZeroRotationKeepsPoseAndOnlyLocalWritesWarn()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var go = scene.CreateObject();
		var pose = new Transform( Vector3.Up, Rotation.FromYaw( 45 ) );
		go.LocalTransform = pose;

		var warnings = 0;
		void Capture( LogEvent entry )
		{
			if ( entry.Level == LogLevel.Warn && entry.Message.Contains( "Rotation.Identity" ) )
				warnings++;
		}

		ExceptionThrottle.Clear();
		Logging.OnEmitted += Capture;
		try
		{
			go.Transform.FromNetwork( pose.WithRotation( default ), true, 1 );
			Assert.AreEqual( 0, warnings );
			for ( var i = 0; i < 100; i++ )
				go.LocalRotation = default;

			Assert.IsTrue( warnings > 0 && warnings < 100 );
			Assert.AreEqual( pose, go.LocalTransform );
			go.LocalRotation = Rotation.Identity;
			Assert.AreEqual( Rotation.Identity, go.LocalRotation );
		}
		finally
		{
			Logging.OnEmitted -= Capture;
			ExceptionThrottle.Clear();
			scene.Destroy();
		}
	}

	[TestMethod]
	public void InvalidTransformsKeepLastPose()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var go = scene.CreateObject();
		var pose = new Transform( new Vector3( 10, 20, 30 ), Rotation.FromYaw( 45 ), new Vector3( -1, 0, 2 ) );
		go.LocalTransform = pose;

		var changes = 0;
		go.Transform.OnTransformChanged += () => changes++;

		foreach ( var f in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity } )
		{
			var vector = new Vector3( 1, f, 1 );
			foreach ( var invalid in new[] { pose.WithPosition( vector ), pose.WithScale( vector ), pose.WithRotation( new Rotation( 0, 0, 0, f ) ) } )
			{
				Assert.IsFalse( invalid.IsValid );
				go.LocalTransform = invalid;
				go.WorldTransform = invalid;
				go.Transform.SetLocalTransformExact( invalid );
				Assert.IsFalse( go.Transform.SetLocalTransformFast( invalid ) );
				go.Transform.FromNetwork( invalid, false, 1 );
				go.Transform.FromNetwork( invalid, true, 2 );
				Assert.AreEqual( pose, go.Transform.TargetLocal );
				Assert.AreEqual( pose, go.Transform.InterpolatedLocal );
			}
		}

		Assert.AreEqual( 0, changes );
		go.Transform.FromNetwork( Transform.Zero, true, 3 );
		Assert.AreEqual( Transform.Zero, go.LocalTransform );
		Assert.AreEqual( 1, changes );
		scene.Destroy();
	}

	/// <summary>
	/// Outside of a fixed update a transform set is applied directly - the
	/// interpolated local transform immediately matches the target.
	/// </summary>
	[TestMethod]
	public void DirectSetUpdatesInterpolatedLocal()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.LocalPosition = new Vector3( 7, 8, 9 );

		Assert.IsTrue( go.Transform.InterpolatedLocal.Position.AlmostEqual( new Vector3( 7, 8, 9 ) ) );
		Assert.IsTrue( go.Transform.Local.Position.AlmostEqual( new Vector3( 7, 8, 9 ) ) );

		scene.Destroy();
	}

	/// <summary>
	/// A move made during a fixed update reaches its exact target once interpolation
	/// is cleared - ClearInterpolation snaps the transform to its final destination
	/// regardless of any interpolation that was in flight.
	/// </summary>
	[TestMethod]
	public void ClearInterpolationSnapsToTarget()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var mover = go.Components.Create<FixedStepMover>();
		mover.Target = new Vector3( 100, 50, 25 );

		scene.GameTick();

		Assert.AreEqual( 1, mover.Moves );

		go.Transform.ClearInterpolation();

		Assert.IsTrue( go.WorldPosition.AlmostEqual( mover.Target ), $"{go.WorldPosition}" );
		Assert.IsTrue( go.Transform.InterpolatedLocal.Position.AlmostEqual( mover.Target ) );

		scene.Destroy();
	}

	/// <summary>
	/// Rotating by a tiny angle every fixed update must add up through the
	/// interpolated path, not get dropped as "no change".
	/// </summary>
	[TestMethod]
	public void SmallFixedUpdateRotationsAccumulate()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();

		// Fixed-step writes only interpolate once the object has a set position to move from
		go.WorldPosition = new Vector3( 1, 0, 0 );

		var rotator = go.Components.Create<FixedStepRotator>();
		rotator.YawPerStep = 0.001f;

		var interpolatedFrames = 0;

		// Four frames per fixed update, so most frames land part way through a step
		for ( int i = 0; i < 1200; i++ )
		{
			scene.GameTick( 0.005 );

			if ( !go.Transform.InterpolatedLocal.Rotation.Equals( go.Transform.TargetLocal.Rotation ) )
				interpolatedFrames++;
		}

		Assert.IsTrue( rotator.Steps > 100, $"Only {rotator.Steps} fixed updates ran" );

		// The rendered rotation has to keep up by itself, before anything snaps it to the target
		Assert.AreEqual( rotator.Steps * rotator.YawPerStep, go.Transform.InterpolatedLocal.Rotation.Yaw(), 0.02f, "Interpolated" );
		Assert.IsTrue( interpolatedFrames > 100, $"Only {interpolatedFrames} frames were interpolated" );

		go.Transform.ClearInterpolation();
		Assert.AreEqual( rotator.Steps * rotator.YawPerStep, go.LocalRotation.Yaw(), 0.02f );

		scene.Destroy();
	}

	/// <summary>
	/// A fixed-update move interpolates the parent over the next frames. Once the
	/// interpolation reaches its target, its buffer entries stay until culled; those
	/// frames must not keep notifying the whole subtree when the pose hasn't changed.
	/// Every notification a deep descendant receives must correspond to a change.
	/// </summary>
	[TestMethod]
	public void FixedUpdateInterpolationOnlyNotifiesDescendantsOnChange()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var parent = scene.CreateObject();

		// Fixed-step writes only interpolate once the object has a set position to move from
		parent.WorldPosition = new Vector3( 1, 0, 0 );

		var mover = parent.Components.Create<FixedStepMover>();
		mover.Target = new Vector3( 100, 0, 0 );

		var middle = new GameObject( parent );
		middle.LocalPosition = new Vector3( 0, 10, 0 );
		var leaf = new GameObject( middle );
		leaf.LocalPosition = new Vector3( 0, 0, 5 );

		var notifications = 0;
		var redundant = 0;
		var sawInterpolation = false;
		Transform? lastInterp = null;
		Transform? lastTarget = null;

		static bool Same( Transform a, Transform b ) =>
			a.Position.Equals( b.Position ) && a.Rotation.Equals( b.Rotation ) && a.Scale.Equals( b.Scale );

		leaf.Transform.OnTransformChanged += () =>
		{
			var interp = parent.Transform.InterpolatedLocal;
			var target = parent.Transform.TargetLocal;

			notifications++;
			if ( !interp.Position.Equals( target.Position ) ) sawInterpolation = true;

			if ( lastInterp is Transform li && lastTarget is Transform lt && Same( li, interp ) && Same( lt, target ) )
				redundant++;

			lastInterp = interp;
			lastTarget = target;
		};

		for ( int i = 0; i < 80; i++ )
			scene.GameTick( 0.005 );

		Assert.AreEqual( 1, mover.Moves );
		Assert.IsTrue( sawInterpolation, "The fixed-update move should have been interpolated" );
		Assert.IsTrue( notifications > 1 );
		Assert.AreEqual( 0, redundant, $"{redundant} of {notifications} descendant notifications had no transform change" );

		// Interpolation still settles on the exact target
		Assert.IsFalse( parent.Transform.Interpolate );
		Assert.IsTrue( parent.Transform.InterpolatedLocal.Position.AlmostEqual( mover.Target ) );
		Assert.IsTrue( leaf.WorldPosition.AlmostEqual( new Vector3( 100, 10, 5 ) ), $"{leaf.WorldPosition}" );
		Assert.IsTrue( leaf.Transform.InterpolatedWorld.Position.AlmostEqual( new Vector3( 100, 10, 5 ) ) );

		scene.Destroy();
	}

	/// <summary>
	/// DisableProxy with no proxy installed returns nothing to dispose - there's no
	/// proxy to restore.
	/// </summary>
	[TestMethod]
	public void DisableProxyWithoutProxyReturnsNull()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();

		Assert.IsNull( go.Transform.Proxy );
		Assert.IsNull( go.Transform.DisableProxy() );

		scene.Destroy();
	}
}
