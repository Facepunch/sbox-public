using Sandbox.MovieMaker;
using Sandbox.MovieMaker.Compiled;
using System.Linq;

namespace Editor.MovieMaker;

#nullable enable

[MovieModification( "Motion to AnimGraph Parameters",
	Description = "Create movement related AnimGraph parameter tracks to match the world-space motion of a renderer.",
	Group = "Skinned Model Renderer",
	Icon = "directions_run" )]
public class MotionToAnimParams : BlendModification
{
	/// <summary>
	/// How far above the renderer's origin to start tracing for ground, so we don't start inside it.
	/// </summary>
	private const float GroundTraceStart = 8f;

	/// <summary>
	/// How far below the renderer's origin something counts as ground.
	/// </summary>
	private const float GroundTraceDistance = 4f;

	/// <summary>
	/// Minimum upward speed when leaving the ground for it to count as a jump, rather than walking off a ledge.
	/// </summary>
	private const float MinJumpSpeed = 100f;

	/// <summary>
	/// How far an object's local position can drift and still count as not moving.
	/// </summary>
	private const float PositionTolerance = 0.5f;

	public override bool CanStart( TrackListView trackList, TimeSelection selection )
	{
		return trackList.LastSelected.GetSkinnedModelRendererTrack() is ({ } rendererView, _, _)
			&& GetAncestorObjectTracks( rendererView ).Any( x => x.HasBlocks( selection.TotalTimeRange ) );
	}

	public override void Start( TrackListView trackList, TimeSelection selection )
	{
		var sampleRate = EditMode.Project.SampleRate;
		var timeRange = selection.TotalTimeRange;
		var sampleCount = timeRange.Duration.GetFrameCount( sampleRate );

		if ( sampleCount < 2 ) return;
		if ( trackList.LastSelected.GetSkinnedModelRendererTrack() is not ({ } rendererView, var rendererTrack, var renderer) ) return;

		// Renderer's object first, root last

		var ancestors = GetAncestorObjectTracks( rendererView ).ToArray();

		// The root track's object might have a parent in the scene that the movie doesn't animate

		var sceneParentTransform = ancestors[^1].Object?.Parent is { } sceneParent and not Scene
			? sceneParent.WorldTransform
			: Transform.Zero;

		var transforms = new Transform[sampleCount];
		var velocities = new Vector3[sampleCount];
		var yawSpeeds = new float[sampleCount];
		var accels = new Vector3[sampleCount];

		// Fetch world transform at every frame

		for ( var i = 0; i < sampleCount; i++ )
		{
			var time = timeRange.Start + MovieTime.FromFrames( i, sampleRate );
			var transform = sceneParentTransform;

			for ( var j = ancestors.Length - 1; j >= 0; j-- )
			{
				transform = transform.ToWorld( ancestors[j].GetLocalTransform( time ) );
			}

			transforms[i] = transform;
		}

		// Can only find ground contact if the renderer is in a scene we can trace

		var grounded = renderer?.Scene is { } scene
			? FindGrounded( scene, FindCharacterObject( ancestors, timeRange, sampleRate, sampleCount ) ?? renderer.GameObject, transforms )
			: null;
		var jumps = grounded is not null ? FindJumps( grounded, transforms, sampleRate ) : null;

		// Calculate velocities

		for ( var i = 0; i < sampleCount - 1; i++ )
		{
			velocities[i] = (transforms[i + 1].Position - transforms[i].Position) * sampleRate;
			yawSpeeds[i] = MathX.DeltaDegrees( transforms[i + 1].Rotation.Yaw(), transforms[i].Rotation.Yaw() ) * sampleRate;
		}

		velocities[^1] = velocities[^2];

		// Calculate acceleration

		for ( var i = 0; i < sampleCount - 1; i++ )
		{
			accels[i] = velocities[i + 1] - velocities[i];
		}

		accels[^1] = 0f;

		// Make local to object rotation

		for ( var i = 0; i < sampleCount; i++ )
		{
			velocities[i] = transforms[i].Rotation.Inverse * velocities[i];
			accels[i] = transforms[i].Rotation.Inverse * accels[i];
		}

		// Compiled with all ancestors, so parameter tracks end up under the renderer's track

		var compiledRendererTrack = (CompiledReferenceTrack<SkinnedModelRenderer>)((IProjectTrack)rendererTrack).Compile( headerOnly: true );
		var compiledTracks = new List<ICompiledPropertyTrack>();

		// Legacy AnimGraph1 renderers don't have an Animation.Graph

#pragma warning disable CS0618
		ICompiledTrack compiledParamsTrack = renderer is { Animation.Graph: null }
			? compiledRendererTrack.Property<SkinnedModelRenderer.ParameterAccessor>( nameof( SkinnedModelRenderer.Parameters ) )
			: compiledRendererTrack
				.Property<Sandbox.Animation.AnimationAccessor>( nameof( SkinnedModelRenderer.Animation ) )
				.Property<Sandbox.Animation.GraphParameters>( nameof( Sandbox.Animation.AnimationAccessor.Parameters ) );
#pragma warning restore CS0618

		compiledTracks.Add( compiledParamsTrack.Property<float>( "move_x" )
			.WithSamples( timeRange, sampleRate, velocities.Select( x => x.x ) ) );
		compiledTracks.Add( compiledParamsTrack.Property<float>( "move_y" )
			.WithSamples( timeRange, sampleRate, velocities.Select( x => -x.y ) ) );
		compiledTracks.Add( compiledParamsTrack.Property<float>( "move_z" )
			.WithSamples( timeRange, sampleRate, velocities.Select( x => x.z ) ) );
		compiledTracks.Add( compiledParamsTrack.Property<float>( "move_direction" )
			.WithSamples( timeRange, sampleRate, velocities.Select( GetAngle ) ) );
		compiledTracks.Add( compiledParamsTrack.Property<float>( "move_speed" )
			.WithSamples( timeRange, sampleRate, velocities.Select( x => x.Length ) ) );
		compiledTracks.Add( compiledParamsTrack.Property<float>( "move_groundspeed" )
			.WithSamples( timeRange, sampleRate, velocities.Select( x => x.WithZ( 0f ).Length ) ) );
		compiledTracks.Add( compiledParamsTrack.Property<float>( "move_rotationspeed" )
			.WithSamples( timeRange, sampleRate, yawSpeeds ) );
		compiledTracks.Add( compiledParamsTrack.Property<float>( "skid_x" )
			.WithSamples( timeRange, sampleRate, accels.Select( x => x.x / 800f ) ) );
		compiledTracks.Add( compiledParamsTrack.Property<float>( "skid_y" )
			.WithSamples( timeRange, sampleRate, accels.Select( x => -x.y / 800f ) ) );

		if ( grounded is not null && jumps is not null )
		{
			compiledTracks.Add( compiledParamsTrack.Property<bool>( "b_grounded" )
				.WithSamples( timeRange, sampleRate, grounded ) );

			// Pulse: only true for the sample the jump starts

			compiledTracks.Add( compiledParamsTrack.Property<bool>( "b_jump" )
				.WithSamples( timeRange, sampleRate, jumps ) );
		}

		SetFromTracks( compiledTracks, timeRange, MovieTime.Zero, isAdditive: false );
	}

	/// <summary>
	/// For each sample, is the renderer standing on something? Traces down from its origin, ignoring the
	/// hierarchy it's part of so it doesn't count as its own ground.
	/// </summary>
	private static bool[] FindGrounded( Scene scene, GameObject ignore, IReadOnlyList<Transform> transforms )
	{
		var grounded = new bool[transforms.Count];

		for ( var i = 0; i < transforms.Count; i++ )
		{
			var origin = transforms[i].Position;

			grounded[i] = scene.Trace
				.Ray( origin + Vector3.Up * GroundTraceStart, origin + Vector3.Down * GroundTraceDistance )
				.IgnoreGameObjectHierarchy( ignore )
				.Run().Hit;
		}

		return grounded;
	}

	/// <summary>
	/// The object whose motion moves the renderer, so its hierarchy (including any collider) isn't counted as ground.
	/// Walks up from the renderer's object past objects that don't move, like a "Body" child at a fixed offset,
	/// stopping at the root track's object.
	/// </summary>
	private static GameObject? FindCharacterObject( IReadOnlyList<ObjectTransformTracks> ancestors, MovieTimeRange timeRange, int sampleRate, int sampleCount )
	{
		foreach ( var ancestor in ancestors )
		{
			if ( !ancestor.IsPositionConstant( timeRange, sampleRate, sampleCount ) ) return ancestor.Object;
		}

		return ancestors[^1].Object;
	}

	/// <summary>
	/// A jump starts on the last grounded sample before leaving the ground, if moving upwards fast enough.
	/// </summary>
	private static bool[] FindJumps( bool[] grounded, IReadOnlyList<Transform> transforms, int sampleRate )
	{
		var jumps = new bool[grounded.Length];

		for ( var i = 0; i < grounded.Length - 1; i++ )
		{
			if ( !grounded[i] || grounded[i + 1] ) continue;

			var verticalSpeed = (transforms[i + 1].Position.z - transforms[i].Position.z) * sampleRate;

			jumps[i] = verticalSpeed >= MinJumpSpeed;
		}

		return jumps;
	}

	/// <summary>
	/// <see cref="GameObject"/> tracks from the renderer's object up to the root, so we can combine their
	/// transforms into the renderer's world transform.
	/// </summary>
	private static IEnumerable<ObjectTransformTracks> GetAncestorObjectTracks( TrackView rendererView )
	{
		for ( var view = rendererView.Parent; view is { Track: ProjectReferenceTrack<GameObject> }; view = view.Parent )
		{
			yield return new ObjectTransformTracks( view );
		}
	}

	/// <summary>
	/// Transform tracks of a <see cref="GameObject"/> track. Falls back to the bound object's current local transform
	/// for anything without blocks.
	/// </summary>
	private sealed class ObjectTransformTracks( TrackView view )
	{
		public GameObject? Object { get; } = view.Target.Value as GameObject;

		private readonly ProjectPropertyTrack<Vector3>? _position = view.Find( nameof( GameObject.LocalPosition ) )?.Track as ProjectPropertyTrack<Vector3>;
		private readonly ProjectPropertyTrack<Rotation>? _rotation = view.Find( nameof( GameObject.LocalRotation ) )?.Track as ProjectPropertyTrack<Rotation>;
		private readonly ProjectPropertyTrack<Vector3>? _scale = view.Find( nameof( GameObject.LocalScale ) )?.Track as ProjectPropertyTrack<Vector3>;

		public bool HasBlocks( MovieTimeRange timeRange ) =>
			_position?.GetBlocks( timeRange ).Any() is true
			|| _rotation?.GetBlocks( timeRange ).Any() is true
			|| _scale?.GetBlocks( timeRange ).Any() is true;

		/// <summary>
		/// True if this object's local position doesn't change during <paramref name="timeRange"/>, whatever its value.
		/// </summary>
		public bool IsPositionConstant( MovieTimeRange timeRange, int sampleRate, int sampleCount )
		{
			if ( _position is not { Blocks.Count: > 0 } ) return true;

			var first = _position.GetLastValue( timeRange.Start );

			for ( var i = 1; i < sampleCount; i++ )
			{
				var time = timeRange.Start + MovieTime.FromFrames( i, sampleRate );

				if ( !_position.GetLastValue( time ).AlmostEqual( first, PositionTolerance ) ) return false;
			}

			return true;
		}

		public Transform GetLocalTransform( MovieTime time ) => new(
			_position is { Blocks.Count: > 0 } ? _position.GetLastValue( time ) : Object?.LocalPosition ?? Vector3.Zero,
			_rotation is { Blocks.Count: > 0 } ? _rotation.GetLastValue( time ) : Object?.LocalRotation ?? Rotation.Identity,
			_scale is { Blocks.Count: > 0 } ? _scale.GetLastValue( time ) : Object?.LocalScale ?? Vector3.One );
	}

	private static float GetAngle( Vector3 localVelocity )
	{
		return MathF.Atan2( localVelocity.y, localVelocity.x ).RadianToDegree().NormalizeDegrees();
	}
}
