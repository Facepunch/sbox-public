using System.Collections;
using Sandbox.MovieMaker;
using Sandbox.MovieMaker.Compiled;
using Sandbox.MovieMaker.Properties;
using System.Linq;
using System.Reflection;

namespace Editor.MovieMaker;

#nullable enable

public record BakeAnimationsOptions(
	int SampleRate = MovieProject.DefaultSampleRate,
	bool IncludeRootMotion = false,
	Action<SceneModel>? OnInitialize = null,
	Action<SceneModel, float, MovieTime>? OnUpdate = null,
	CompiledReferenceTrack<SkinnedModelRenderer>? ParentTrack = null );

public static class TrackExtensions
{
	public static ProjectReferenceTrack<GameObject>? GetGameObjectTrack( this IProjectTrack? track )
	{
		while ( track is not null )
		{
			if ( track is ProjectReferenceTrack<GameObject> match )
			{
				return match;
			}

			track = track.Parent;
		}

		return null;
	}

	public static IEnumerable<TrackView> GetLocalPositionTracks( this TrackListView listView, MovieTimeRange timeRange )
	{
		return listView.UnlockedTracks
			.Where( x => x is { Track: ProjectReferenceTrack<GameObject> }
				&& x.Find( nameof( GameObject.LocalPosition ) ) is { Track: ProjectPropertyTrack<Vector3> posTrack }
				&& posTrack.GetBlocks( timeRange ).Any() )
			.Select( x => x.Find( nameof( GameObject.LocalPosition ) )! );
	}

	public static IEnumerable<TrackView> GetSkinnedModelRendererTracksWithParameters( this TrackListView listView, MovieTimeRange timeRange )
	{
		return listView.UnlockedTracks
			.Where( x => x is { Track: ProjectReferenceTrack<SkinnedModelRenderer> } )
			.Where( x => x.GetAnimParamTracks().Any(
				y => y.Track is IProjectPropertyTrack propertyTrack && propertyTrack.GetBlocks( timeRange ).Any() ) );
	}

	/// <summary>
	/// Path from a <see cref="SkinnedModelRenderer"/> to its anim graph parameters.
	/// </summary>
	public const string AnimParamsPath = $"{nameof( SkinnedModelRenderer.Animation )}.{nameof( Sandbox.Animation.AnimationAccessor.Parameters )}";

	/// <summary>
	/// Path from a <see cref="SkinnedModelRenderer"/> to its anim graph triggers.
	/// </summary>
	public const string AnimTriggersPath = $"{nameof( SkinnedModelRenderer.Animation )}.{GraphTriggerAccessor.PropertyName}";

	/// <summary>
	/// Anim graph parameter tracks of a <see cref="SkinnedModelRenderer"/> track: in its <see cref="AnimParamsPath"/>,
	/// its <see cref="AnimTriggersPath"/>, and in the legacy <see cref="SkinnedModelRenderer.Parameters"/>.
	/// </summary>
	public static IEnumerable<TrackView> GetAnimParamTracks( this TrackView rendererView )
	{
#pragma warning disable CS0618
		return (rendererView.Find( AnimParamsPath )?.Children ?? [])
			.Concat( rendererView.Find( AnimTriggersPath )?.Children ?? [] )
			.Concat( rendererView.Find( nameof( SkinnedModelRenderer.Parameters ) )?.Children ?? [] );
#pragma warning restore CS0618
	}

	/// <summary>
	/// Finds the <see cref="SkinnedModelRenderer"/> track for <paramref name="trackView"/>: the track itself or an
	/// ancestor, or the renderer component of a <see cref="GameObject"/> track.
	/// </summary>
	public static (TrackView TrackView, ProjectReferenceTrack<SkinnedModelRenderer> Track, SkinnedModelRenderer? BoundRenderer)? GetSkinnedModelRendererTrack( this TrackView? trackView )
	{
		while ( true )
		{
			if ( trackView?.Track is ProjectReferenceTrack<GameObject> )
			{
				trackView = trackView.Children.FirstOrDefault( x => x.Track is IReferenceTrack<SkinnedModelRenderer> );
			}

			if ( trackView is null ) return null;

			if ( trackView is { Track: ProjectReferenceTrack<SkinnedModelRenderer> track, Target: ITrackReference<SkinnedModelRenderer> reference } )
			{
				return reference.IsBound ? (trackView, track, reference.Value) : (trackView, track, null);
			}

			trackView = trackView.Parent;
		}
	}

	public static IReadOnlyList<ICompiledPropertyTrack> BakeAnimation( this SkinnedModelRenderer renderer, MovieTimeRange timeRange, BakeAnimationsOptions? options = null )
	{
		options ??= new BakeAnimationsOptions();

		var compiledRootTrack = options.ParentTrack?.Parent ?? MovieClip.RootGameObject( renderer.GameObject.Name );
		var compiledRendererTrack = options.ParentTrack ?? compiledRootTrack.Component<SkinnedModelRenderer>();

		var sampleRate = options.SampleRate;
		var samplePeriod = 1f / sampleRate;

		var dummyWorld = new SceneWorld();

		var compiledTracks = new List<ICompiledPropertyTrack>();
		var sourceModel = renderer.Model;

		try
		{
			var dummyModel = new SceneModel( dummyWorld, renderer.Model, Transform.Zero );

			options.OnInitialize?.Invoke( dummyModel );

			dummyModel.Update( 0f );

			var sampleCount = timeRange.Duration.GetFrameCount( sampleRate );

			var boneTrackData = Enumerable.Range( 0, sourceModel.BoneCount )
				.Select( _ => new List<Transform>( sampleCount ) )
				.ToArray();

			var rootMotionData = new List<Transform>();
			var prevRootMotion = Transform.Zero;

			for ( var i = 0; i <= sampleCount; ++i )
			{
				var time = MovieTime.FromFrames( i, sampleRate );

				options.OnUpdate?.Invoke( dummyModel, samplePeriod, time );

				for ( var boneIndex = 0; boneIndex < boneTrackData.Length; ++boneIndex )
				{
					boneTrackData[boneIndex].Add( dummyModel.GetParentSpaceBone( boneIndex ) );
				}

				prevRootMotion = dummyModel.RootMotion.ToWorld( prevRootMotion );

				rootMotionData.Add( prevRootMotion );

				dummyModel.Update( samplePeriod );
			}

			var compiledBonesTrack = compiledRendererTrack.Property<BoneAccessor>( "Bones" );

			for ( var boneIndex = 0; boneIndex < boneTrackData.Length; ++boneIndex )
			{
				var boneName = sourceModel.GetBoneName( boneIndex );
				var samples = boneTrackData[boneIndex];

				var track = compiledBonesTrack
					.Property<Transform>( boneName );

				var first = samples[0];

				track = samples.All( sample => sample.AlmostEqual( first ) )
					? track.WithConstant( timeRange, first )
					: track.WithSamples( timeRange, sampleRate, [.. samples] );

				compiledTracks.Add( track );
			}

			if ( !options.IncludeRootMotion )
			{
				return compiledTracks;
			}

			var baseTransform = renderer.LocalTransform;

			for ( var i = 0; i < rootMotionData.Count; ++i )
			{
				rootMotionData[i] = baseTransform.ToWorld( rootMotionData[i] );
			}

			var compiledPositionTrack = compiledRootTrack
				.Property<Vector3>( nameof( GameObject.LocalPosition ) )
				.WithSamples( timeRange, sampleRate, rootMotionData.Select( x => x.Position ) );

			var compiledRotationTrack = compiledRootTrack
				.Property<Rotation>( nameof( GameObject.LocalRotation ) )
				.WithSamples( timeRange, sampleRate, rootMotionData.Select( x => x.Rotation ) );

			compiledTracks.Add( compiledPositionTrack );
			compiledTracks.Add( compiledRotationTrack );

			return compiledTracks;
		}
		finally
		{
			dummyWorld.Delete();
		}
	}

	public static IEnumerable<TrackView> SelectDescendants( this IEnumerable<TrackView> trackViews )
	{
		var queue = new Queue<TrackView>( trackViews );
		var set = new HashSet<TrackView>();

		while ( queue.TryDequeue( out var next ) )
		{
			if ( !set.Add( next ) ) continue;

			yield return next;

			foreach ( var child in next.Children )
			{
				queue.Enqueue( child );
			}
		}
	}
}
