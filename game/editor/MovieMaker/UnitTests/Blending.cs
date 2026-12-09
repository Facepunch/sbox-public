using System.Linq;
using Sandbox.MovieMaker;

namespace Editor.MovieMaker.Test;

[TestClass]
public class Blending
{
	private static readonly MovieTimeRange TrackTimeRange = (MovieTime.Zero, MovieTime.FromSeconds( 2 ));
	private static readonly TimeSelection Selection = new( (MovieTime.FromSeconds( 0.5 ), MovieTime.FromSeconds( 1.5 )), InterpolationMode.Linear );
	private static readonly BlendOptions Additive = BlendOptions.Default with { IsAdditive = true };

	/// <summary>
	/// Additively blend a change from <paramref name="before"/> to <paramref name="after"/> onto a track that's
	/// constantly <paramref name="original"/>, and return the result in the middle of the selection.
	/// </summary>
	private static T Blend<T>( T original, T before, T after )
	{
		var modification = new SignalBlendModification<T>( after, before );
		var block = modification.Apply( [new PropertyBlock<T>( original, TrackTimeRange )], Selection, Additive ).Single();

		return block.GetValue( MovieTime.FromSeconds( 1 ) );
	}

	/// <summary>
	/// Values like <see cref="bool"/> can't be added together, so an additive edit replaces the existing
	/// value inside the selection instead of being discarded.
	/// </summary>
	[TestMethod]
	public void AdditiveBoolReplaces()
	{
		Assert.IsFalse( Blend( original: true, before: true, after: false ) );
	}

	/// <summary>
	/// Values that can be added together still have the change added to the existing value.
	/// </summary>
	[TestMethod]
	public void AdditiveFloatAdds()
	{
		Assert.AreEqual( 12f, Blend( original: 10f, before: 1f, after: 3f ) );
	}
}
