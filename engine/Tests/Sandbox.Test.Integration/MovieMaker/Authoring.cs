using System.Linq;
using Sandbox.MovieMaker;
using Sandbox.MovieMaker.Compiled;

namespace MovieMakerTests;

/// <summary>
/// Exercises the shared authoring model without the editor Movie Maker addon.
/// </summary>
[TestClass]
public sealed class AuthoringTest : SceneTestBase
{
	/// <summary>
	/// Moving tracks updates roots and rejects cycles or tracks from another project.
	/// </summary>
	[TestMethod]
	public void ReparentTracks()
	{
		var project = new MovieProject();
		var parent = project.AddReferenceTrack( "Parent", typeof( GameObject ) );
		var child = project.AddReferenceTrack( "Child", typeof( GameObject ) );
		project.SetParent( child, parent );

		Assert.AreSame( parent, child.Parent );
		Assert.AreEqual( 1, project.RootTracks.Count );
		Assert.ThrowsException<System.ArgumentException>( () => project.SetParent( parent, child ) );
		Assert.ThrowsException<System.ArgumentException>( () => project.SetParent( child,
			new MovieProject().AddReferenceTrack( "Other", typeof( GameObject ) ) ) );

		project.SetParent( child, null );
		Assert.IsNull( child.Parent );
		Assert.AreEqual( 2, project.RootTracks.Count );
		Assert.AreEqual( 0, parent.Children.Count );
	}

	/// <summary>
	/// Keyframes survive project serialization and compile into playable camera animation.
	/// </summary>
	[TestMethod]
	public void KeyframesRoundTripAndPlay()
	{
		var project = new MovieProject { SampleRate = 60, Icon = "videocam", Color = Color.Red };
		var root = project.AddReferenceTrack( "Camera", typeof( GameObject ) );
		var camera = project.AddReferenceTrack( "CameraComponent", typeof( CameraComponent ), root );
		var track = project.AddPropertyTrack( nameof( CameraComponent.FieldOfView ), typeof( float ), camera );
		track.SetBlocks( [new PropertyBlock<float>( PropertySignal.FromKeyframes( [
			new Keyframe<float>( 0, 60, KeyframeInterpolation.Linear ),
			new Keyframe<float>( 2, 100, KeyframeInterpolation.Linear )
		] ), (0, 2) )] );

		var restored = Json.Deserialize<MovieProject>( Json.Serialize( project ) );
		Assert.AreEqual( "videocam", restored.Icon );
		Assert.AreEqual( Color.Red, restored.Color );
		Assert.AreEqual( 60, restored.SampleRate );
		Assert.AreEqual( 2d, restored.Duration.TotalSeconds );
		Assert.IsInstanceOfType<IKeyframeSignal>( restored.Tracks.OfType<IProjectPropertyTrack>().Single().Blocks.Single().Signal );

		var player = new GameObject().AddComponent<MoviePlayer>();
		player.Clip = restored.Compile();
		player.Position = MovieTime.FromSeconds( 1 );

		Assert.AreEqual( 80f, player.Scene.GetAllComponents<CameraComponent>().Single().FieldOfView, 0.001f );
	}

	/// <summary>
	/// A saved in-game movie retains both sampled animation and editable project data.
	/// </summary>
	[TestMethod]
	public void SampledMovieRetainsAuthoringData()
	{
		var root = MovieClip.RootGameObject( "Camera" );
		var clip = MovieClip.FromTracks( root.Property<Vector3>( nameof( GameObject.WorldPosition ) )
			.WithSamples( (0, 1), 2, [Vector3.Zero, Vector3.Up * 50, Vector3.Up * 100] ) );
		var project = new MovieProject( clip );
		var resource = clip.ToResource();
		resource.EditorData = project.Serialize();

		var restored = Json.Deserialize<EmbeddedMovieResource>( Json.Serialize( resource ) );
		Assert.IsNotNull( restored.Compiled );
		Assert.IsNotNull( restored.EditorData );

		var editable = new MovieProject();
		editable.Deserialize( restored.EditorData );
		var position = editable.Compile().GetProperty<Vector3>( "Camera", nameof( GameObject.WorldPosition ) );
		Assert.IsTrue( position.TryGetValue( 0.5, out var value ) );
		Assert.AreEqual( Vector3.Up * 50, value );
	}
	/// <summary>
	/// Imported track graphs cannot introduce recursive parent chains or dangling parents.
	/// </summary>
	[TestMethod]
	[DataRow( "self" )]
	[DataRow( "cycle" )]
	[DataRow( "missing" )]
	public void RejectInvalidParentGraph( string kind )
	{
		var project = new MovieProject();
		var first = project.AddReferenceTrack( "First", typeof( GameObject ) );
		var second = project.AddReferenceTrack( "Second", typeof( GameObject ) );
		var json = project.Serialize();
		var tracks = json["Tracks"]!;
		tracks[first.Id.ToString()]!["ParentId"] = kind == "self" ? first.Id : kind == "cycle" ? second.Id : System.Guid.NewGuid();
		if ( kind == "cycle" ) tracks[second.Id.ToString()]!["ParentId"] = first.Id;

		var restored = new MovieProject();
		Assert.ThrowsException<System.Text.Json.JsonException>( () => restored.Deserialize( json ) );
		// A rejected import must not leave a cycle behind either.
		foreach ( var track in restored.Tracks )
		{
			var depth = 0;
			for ( var parent = track.Parent; parent is not null; parent = parent.Parent )
				Assert.IsTrue( ++depth < restored.Tracks.Count );
		}
	}

	/// <summary>
	/// A track whose target type no longer exists is dropped with its children; the rest still loads.
	/// </summary>
	[TestMethod]
	public void DropTracksUnderUnknownType()
	{
		var project = new MovieProject();
		var root = project.AddReferenceTrack( "Camera", typeof( GameObject ) );
		var camera = project.AddReferenceTrack( "CameraComponent", typeof( CameraComponent ), root );
		project.AddPropertyTrack( nameof( CameraComponent.FieldOfView ), typeof( float ), camera );
		var json = project.Serialize();
		json["Tracks"]![camera.Id.ToString()]!["TargetType"] = "MissingComponentType";

		var restored = new MovieProject();
		restored.Deserialize( json );

		Assert.AreEqual( 1, restored.Tracks.Count );
		Assert.AreEqual( root.Id, restored.Tracks.Single().Id );
		Assert.AreEqual( 0, restored.RootTracks.Single().Children.Count );
	}

	/// <summary>
	/// Repetition terminates without wrapping and clips its final interval at the maximum movie time.
	/// </summary>
	[TestMethod]
	public void RepeatNearTimeLimit()
	{
		var range = new MovieTimeRange( MovieTime.FromTicks( int.MaxValue - 10 ), MovieTime.MaxValue );
		var repeats = MovieTime.FromTicks( 8 ).Repeat( range ).Take( 10 ).ToArray();
		Assert.AreEqual( 2, repeats.Length );
		Assert.AreEqual( range.Start, repeats[0].Range.Start );
		Assert.AreEqual( range.End, repeats[^1].Range.End );
	}

	/// <summary>
	/// Movie time arithmetic past the tick range throws instead of wrapping around.
	/// </summary>
	[TestMethod]
	public void TimeArithmeticDoesNotWrap()
	{
		Assert.ThrowsException<System.OverflowException>( () => MovieTime.MaxValue + MovieTime.FromTicks( 1 ) );
		Assert.ThrowsException<System.OverflowException>( () => MovieTime.MinValue - MovieTime.FromTicks( 1 ) );
		Assert.ThrowsException<System.OverflowException>( () => MovieTime.MaxValue * 2 );
	}

}
