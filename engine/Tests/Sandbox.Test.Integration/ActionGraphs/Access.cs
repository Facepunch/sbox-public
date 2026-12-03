using Facepunch.ActionGraphs;
using System;

namespace ActionGraphTests;

[Expose]
public static class AccessTestFixtures
{
	[ActionGraphNode( "test.safe" )]
	public static int Safe( int value ) => value;

	[ActionGraphNode( "test.createspan" )]
	public static ReadOnlySpan<T> CreateSpan<T>( in T value ) => new( in value );

	private static int[] _values = [1, 2, 3];

	public static int SafeProperty { get; set; }

	public static ReadOnlySpan<int> SpanProperty => _values;

	public static ref int RefProperty => ref _values[0];

	public static unsafe int* PointerField;
}

[TestClass]
public class AccessTest : ActionGraphTestBase
{
	public delegate ReadOnlySpan<T> SpanOver<T>( T seed );

	private ActionGraphDelegate<T> CreateWrapperGraph<T>( Func<ActionGraph, Node> createInnerNode )
		where T : Delegate
	{
		var action = ActionGraph.CreateDelegate<T>( Nodes );
		var inner = createInnerNode( action.Graph );

		inner.UpdateParameters();

		var input = action.Graph.InputNode!;
		var output = action.Graph.PrimaryOutputNode!;

		action.Graph.SetLink( inner.Inputs.Signal, input.Outputs.Signal );
		action.Graph.SetLink( output.Inputs.Signal, inner.Outputs.Signal );
		// Rejected members don't resolve, so their nodes have no value or result to link

		if ( inner.Inputs.TryGetValue( "value", out var valueInput ) )
		{
			action.Graph.SetLink( valueInput, input.Outputs["seed"] );
		}

		if ( inner.Outputs.TryGetValue( "_result", out var resultOutput ) )
		{
			action.Graph.SetLink( output.Inputs.Result, resultOutput );
		}

		return action;
	}

	[TestMethod]
	public void Control()
	{
		Assert.IsNotNull( Nodes.Get( "test.safe" ) );
	}

	[TestMethod]
	public void NoRefReturnCall()
	{
		var action = CreateWrapperGraph<SpanOver<int>>( graph =>
		{
			var createSpan = graph.AddNode( Nodes.CallMethod );

			createSpan.Properties.Type.Value = typeof( AccessTestFixtures );
			createSpan.Properties.Name.Value = nameof( AccessTestFixtures.CreateSpan );
			createSpan.Properties.IsStatic.Value = true;

			return createSpan;
		} );

		// Invalid graphs throw every validation error at once

		var e = Assert.ThrowsException<AggregateException>( () => action.Delegate( 100 ) );

		Assert.IsTrue( e.InnerExceptions.OfType<ValidationException>()
			.Any( x => x.Message == "Unable to resolve method." ) );
	}

	private Node CreatePropertyNode( string name )
	{
		var action = ActionGraph.CreateDelegate<Action>( Nodes );
		var node = action.Graph.AddNode( Nodes.Property );

		node.Properties.Type.Value = typeof( AccessTestFixtures );
		node.Properties.Name.Value = name;
		node.UpdateParameters();

		return node;
	}

	private static bool IsInaccessible( Node node ) => node.GetMessages()
		.Any( x => x.IsError && x.Value.EndsWith( "is inaccessible." ) );

	[TestMethod]
	public void SafePropertyAccess()
	{
		var node = CreatePropertyNode( nameof( AccessTestFixtures.SafeProperty ) );

		Assert.IsFalse( IsInaccessible( node ) );
		Assert.IsTrue( node.Outputs.ContainsKey( "_result" ) );
	}

	[TestMethod]
	[DataRow( nameof( AccessTestFixtures.SpanProperty ) )]
	[DataRow( nameof( AccessTestFixtures.RefProperty ) )]
	[DataRow( nameof( AccessTestFixtures.PointerField ) )]
	public void UnsafeMemberAccess( string name )
	{
		var node = CreatePropertyNode( name );

		Assert.IsTrue( IsInaccessible( node ) );
	}

	[TestMethod]
	public void NoRefReturnNode()
	{
		var createSpan = typeof( AccessTestFixtures ).GetMethod( nameof( AccessTestFixtures.CreateSpan ) )!;

		Assert.IsTrue( AddAssemblyResult.Errors.ContainsKey( createSpan ) );
		Assert.IsNull( Nodes.Get( "test.createspan" ) );
	}
}
