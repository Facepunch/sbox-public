using Sandbox.Animation;
using System;
using System.Collections.Generic;

namespace ResourceTests;

[TestClass]
public class GraphBuilderValidationTests
{
	[TestMethod]
	public void EmptyAnimationIdentitiesAreRejectedWithoutNativeInterop()
	{
		var builder = Graph.Builder;
		foreach ( var path in new[] { null, "", " \t" } )
		{
			Assert.ThrowsException<ArgumentException>( () => builder.Clip( new ResourceId { Guid = Guid.Empty, Path = path } ) );
			Assert.ThrowsException<ArgumentException>( () => builder.Clip( new ResourceId { Path = path } ) );
			Assert.ThrowsException<ArgumentException>( () => builder.ReferencedGraph( new ResourceId { Guid = Guid.Empty, Path = path } ) );
		}
	}

	[TestMethod]
	public void BlendSpaceRejectsRangeOutsideSources()
	{
		var builder = Graph.Builder;
		var speed = builder.FloatParameter( "speed" );
		var sources = new[] { builder.Clip( "a.vanim" ), builder.Clip( "b.vanim" ) };

		Assert.ThrowsException<ArgumentOutOfRangeException>( () =>
			builder.BlendSpace( speed, sources, [(0, 5, 0f, 1f)], true ) );
	}

	[TestMethod]
	public void BlendSpace2DRejectsIndicesOutsideSources()
	{
		var builder = Graph.Builder;
		var x = builder.FloatParameter( "x" );
		var y = builder.FloatParameter( "y" );
		var sources = new[] { builder.Clip( "a.vanim" ), builder.Clip( "b.vanim" ), builder.Clip( "c.vanim" ) };
		var positions = new[] { new Vector2( 0, 0 ), new Vector2( 1, 0 ), new Vector2( 0, 1 ) };

		Assert.ThrowsException<ArgumentOutOfRangeException>( () =>
			builder.BlendSpace2D( x, y, new GraphBuilder.BlendSpace2DSettings { Sources = sources, Positions = positions, Indices = [0, 1, 7], HullIndices = [0, 1, 2] } ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () =>
			builder.BlendSpace2D( x, y, new GraphBuilder.BlendSpace2DSettings { Sources = sources, Positions = positions, Indices = [0, 1, 2], HullIndices = [-1] } ) );
		Assert.ThrowsException<ArgumentException>( () =>
			builder.BlendSpace2D( x, y, new GraphBuilder.BlendSpace2DSettings { Sources = sources, Positions = positions[..2], Indices = [0, 1, 2] } ) );
	}

	[TestMethod]
	public void ParameterizedSelectorRequiresWeightPerOption()
	{
		var builder = Graph.Builder;
		var seed = builder.FloatParameter( "seed" );
		var options = new[] { builder.Clip( "a.vanim" ), builder.Clip( "b.vanim" ) };

		Assert.ThrowsException<ArgumentException>( () =>
			builder.ParameterizedSelector( seed, options, new GraphBuilder.ParameterizedSelectorSettings { HasWeights = true, Weights = [1] } ) );
	}

	[TestMethod]
	public void InputSnapshotsAreNotSharedWithTheCaller()
	{
		var builder = Graph.Builder;
		var x = builder.FloatParameter( "x" );
		var y = builder.FloatParameter( "y" );
		var id = builder.IdParameter( "id" );
		var flag = builder.BoolParameter( "flag" );
		var target = builder.TargetParameter( "target" );
		var clips = new[] { builder.Clip( "a.vanim" ), builder.Clip( "b.vanim" ), builder.Clip( "c.vanim" ) };
		var mask = builder.BoneMask( 1f );

		var sources = new CapturingList<GraphBuilder.Node>( clips );
		var positions = new CapturingList<Vector2>( new Vector2( 0, 0 ), new Vector2( 1, 0 ), new Vector2( 0, 1 ) );
		var indices = new CapturingList<int>( 0, 1, 2 );
		var hull = new CapturingList<int>( 0, 1, 2 );
		builder.BlendSpace2D( x, y, new GraphBuilder.BlendSpace2DSettings { Sources = sources, Positions = positions, Indices = indices, HullIndices = hull } );
		AssertNotCaptured( sources, positions, indices, hull );

		var ranges = new CapturingList<(int, int, float, float)>( (0, 1, 0f, 1f) );
		builder.BlendSpace( x, sources, ranges, true );
		AssertNotCaptured( sources, ranges );

		var weights = new CapturingList<int>( 1, 1, 1 );
		builder.ParameterizedSelector( x, sources, new GraphBuilder.ParameterizedSelectorSettings { HasWeights = true, Weights = weights } );
		AssertNotCaptured( sources, weights );

		var options = new CapturingList<(string, GraphBuilder.Node)>( ("a", clips[0]), ("b", clips[1]) );
		builder.IdBasedSelector( id, options, new GraphBuilder.IdBasedSelectorSettings() );
		builder.IdBasedSelector( id, options, clips[2] );
		builder.IdBasedClipSelector( id, options, clips[2] );
		builder.TargetSelector( target, sources );
		AssertNotCaptured( sources, options );

		var masks = new CapturingList<(string, GraphBuilder.Node)>( ("a", mask) );
		builder.BoneMaskSelector( id, mask, masks );
		AssertNotCaptured( masks );

		var bones = new CapturingList<GraphBuilder.LookAtBone>( new GraphBuilder.LookAtBone( "spine", 1f ) );
		builder.LookAt( clips[0], x, y, new GraphBuilder.LookAtSettings { ReferenceBone = "head", Bones = bones } );
		AssertNotCaptured( bones );

		var names = new CapturingList<string>( "a", "b" );
		builder.Clip( "d.vanim", new GraphBuilder.ClipSettings { GraphEvents = names } );
		builder.IdCompare( id, names );
		var machine = builder.StateMachine();
		machine.AddState( clips[0], names, names, names );
		AssertNotCaptured( names );

		var floats = new CapturingList<(GraphBuilder.Node, float)>( (flag, 1f) );
		var mapping = new CapturingList<(string, float)>( ("a", 1f) );
		var ids = new CapturingList<(GraphBuilder.Node, string)>( (flag, "a") );
		builder.FloatSelector( floats );
		builder.IdToFloat( id, mapping );
		builder.IdSelect( ids );
		AssertNotCaptured( floats, mapping, ids );
	}

	static void AssertNotCaptured( params ICapturing[] lists )
	{
		foreach ( var list in lists )
			Assert.IsFalse( list.Captured, "The builder handed its snapshot array to the caller's CopyTo" );
	}

	interface ICapturing
	{
		bool Captured { get; }
	}

	sealed class CapturingList<T>( params T[] items ) : IReadOnlyList<T>, ICollection<T>, ICapturing
	{
		public bool Captured { get; private set; }

		public T this[int index] => items[index];
		public int Count => items.Length;
		public bool IsReadOnly => true;

		public void CopyTo( T[] array, int arrayIndex )
		{
			Captured = true;
			items.CopyTo( array, arrayIndex );
		}

		public bool Contains( T item ) => Array.IndexOf( items, item ) >= 0;
		public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)items).GetEnumerator();
		System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => items.GetEnumerator();
		public void Add( T item ) => throw new NotSupportedException();
		public void Clear() => throw new NotSupportedException();
		public bool Remove( T item ) => throw new NotSupportedException();
	}
}
