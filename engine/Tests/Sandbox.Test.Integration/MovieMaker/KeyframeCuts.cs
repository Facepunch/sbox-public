using Sandbox.MovieMaker;

namespace MovieMakerTests;

/// <summary>
/// Cuts retain separate outgoing and incoming values when curves are evaluated and compiled.
/// </summary>
[TestClass]
public sealed class KeyframeCutsTest : SceneTestBase
{
	/// <summary>
	/// The final sample before a cut belongs to the outgoing span, even between authored frames.
	/// </summary>
	[TestMethod]
	[DataRow( 24 )]
	[DataRow( 30 )]
	[DataRow( 60 )]
	[DataRow( 120 )]
	public void CompiledCutDoesNotBlendAcrossBoundary( int sampleRate )
	{
		var signal = PropertySignal.FromKeyframes<float>( [
			new( 0, 20, KeyframeInterpolation.Linear ),
			new( 1, 40, KeyframeInterpolation.Linear, KeyframeConnection.EndBlock ),
			new( 1, 100, KeyframeInterpolation.Linear, KeyframeConnection.StartBlock ),
			new( 2, 120, KeyframeInterpolation.Linear )
		] );
		var project = new MovieProject { SampleRate = sampleRate };
		var camera = project.AddReferenceTrack( "Camera", typeof( CameraComponent ) );
		var track = project.AddPropertyTrack( nameof( CameraComponent.FieldOfView ), typeof( float ), camera );
		track.SetBlocks( [new PropertyBlock<float>( signal, (0, 2) )] );

		// Exercise the same saved authoring -> compiled playback path used by the camera app.
		var restored = new MovieProject();
		restored.Deserialize( project.Serialize() );
		var compiled = restored.Compile().GetProperty<float>( "Camera", nameof( CameraComponent.FieldOfView ) );
		foreach ( var seconds in new[] { 1d - 0.5d / sampleRate, 1d, 1d + 0.5d / sampleRate } )
		{
			var time = MovieTime.FromSeconds( seconds );
			Assert.IsTrue( compiled.TryGetValue( time, out var value ) );
			Assert.AreEqual( signal.GetValue( time ), value, 0.001f );
		}
	}

	/// <summary>
	/// Joining cubic takes cannot alter either take's endpoint tangents or motion.
	/// </summary>
	[TestMethod]
	public void CubicCutMatchesSeparateTakes()
	{
		var before = PropertySignal.FromKeyframes<float>( [
			new( 0, 20, KeyframeInterpolation.Cubic ),
			new( 1, 40, KeyframeInterpolation.Cubic )
		] );
		var after = PropertySignal.FromKeyframes<float>( [
			new( 1, 100, KeyframeInterpolation.Cubic ),
			new( 2, 120, KeyframeInterpolation.Cubic )
		] );
		var joined = PropertySignal.FromKeyframes<float>( [
			new( 0, 20, KeyframeInterpolation.Cubic ),
			new( 1, 40, KeyframeInterpolation.Cubic, KeyframeConnection.EndBlock ),
			new( 1, 100, KeyframeInterpolation.Cubic, KeyframeConnection.StartBlock ),
			new( 2, 120, KeyframeInterpolation.Cubic )
		] );

		for ( var frame = 0; frame <= 120; frame++ )
		{
			var time = MovieTime.FromFrames( frame, 60 );
			var expected = (frame < 60 ? before : after).GetValue( time );
			Assert.AreEqual( expected, joined.GetValue( time ), 0.001f );
		}
	}
}
