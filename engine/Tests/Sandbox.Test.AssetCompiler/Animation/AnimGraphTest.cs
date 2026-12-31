using System.Text;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;

namespace TestAssetCompiler;

/// <summary>Animation graphs from before .ag, whose groups and subgraphs are compiled into them.</summary>
[TestClass]
public class AnimGraphTest
{
	const string Current = "animgraph2:version{0f7898b8-5471-45c4-9867-cd9c46bcfdb5}";
	const string Oldest = "generic:version{7412167c-06e9-4698-aff2-e63eb59037e7}";

	static string File( string body, string format = Current ) => $"<!-- kv3 encoding:text:version{{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d}} format:{format} -->\n{{\n{body}\n}}";

	static string Nodes( params string[] nodes ) => $"m_nodeManager = {{ _class = \"CAnimNodeManager\" m_nodes = [ {string.Join( ", ", nodes )} ] }}";

	static string Node( uint id, string type, string more = "" ) => $"{{ key = {{ m_id = {id} }} value = {{ _class = \"{type}\" m_sName = \"{type}{id}\" m_nNodeID = {{ m_id = {id} }} {more} }} }}";

	static string From( uint node, uint output = uint.MaxValue ) => $"{{ m_nodeID = {{ m_id = {node} }} m_outputID = {{ m_id = {output} }} }}";

	/// <summary>A group's outputs or inputs, and what each comes from.</summary>
	static string Items( params (uint Id, string From)[] items ) => $"m_proxyItems = [ {string.Join( ", ", items.Select( x => $"{{ m_name = \"\" m_outputID = {{ m_id = {x.Id} }} m_inputConnection = {x.From} }}" ) )} ]";

	static string Inputs( params (uint Id, string From)[] items ) => $"m_inputConnectionMap = [ {string.Join( ", ", items.Select( x => $"{{ key = {{ m_id = {x.Id} }} value = {x.From} }}" ) )} ]";

	static Kv3Value Graph( ResourceFile file )
	{
		static Kv3Value Convert( object value ) => value switch
		{
			Dictionary<string, object> data => new Kv3ObjectValue( data.Select( x => new Kv3Member( x.Key, Convert( x.Value ) ) ) ),
			object[] items => new Kv3ArrayValue( items.Select( Convert ) ),
			string text => text,
			bool flag => flag,
			null => Kv3NullValue.Instance,
			_ => System.Convert.ToDouble( value ),
		};
		return Convert( Kv3.Read( file.Block( "DATA" ) ) );
	}

	static Kv3Value Find( Kv3Value graph, double id )
	{
		var found = graph.Get( "m_nodeManager" ).GetArray( "m_nodes" ).Single( x => x.Get( "key" ).Get( "m_id" ).AsDouble() == id ).Get( "value" );
		Assert.AreEqual( id, found.Get( "m_nNodeID" ).Get( "m_id" ).AsDouble() );
		return found;
	}

	/// <summary>The node an input comes from.</summary>
	static Kv3Value Input( Kv3Value graph, Kv3Value node, string input = "m_inputConnection" )
	{
		Assert.AreEqual( uint.MaxValue, node.Get( input ).Get( "m_outputID" ).Get( "m_id" ).AsDouble() );
		return Find( graph, node.Get( input ).Get( "m_nodeID" ).Get( "m_id" ).AsDouble() );
	}

	static Kv3Value Final( Kv3Value graph ) => graph.Get( "m_nodeManager" ).GetArray( "m_nodes" ).Select( x => x.Get( "value" ) ).Single( x => x.GetString( "_class" ) == "CRootAnimNode" );

	[TestMethod]
	public void EveryUseOfASubgraphHasItsOwnNodes()
	{
		using var content = new TestContent();

		// Its one output is its input, through a group, with more speed
		content.Write( "faster.vsubgrph", File( Nodes(
			Node( 1, "CGroupInputAnimNode", Items( (50, From( uint.MaxValue )) ) ),
			Node( 2, "CGroupAnimNode", Inputs( (60, From( 1, 50 )) ) + Nodes(
				Node( 1, "CGroupInputAnimNode", Items( (60, From( uint.MaxValue )) ) ),
				Node( 2, "CGroupOutputAnimNode", Items( (70, From( 1, 60 )) ) ) ) ),
			Node( 3, "CSpeedScaleAnimNode", $"m_inputConnection = {From( 2, 70 )}" ),
			Node( 4, "CGroupOutputAnimNode", Items( (80, From( 3 )) ) ) ) + """

			m_localParameters = [ { _class = "CFloatAnimParameter" m_id = { m_id = 5 } m_name = "known" }, { _class = "CFloatAnimParameter" m_id = { m_id = 6 } m_name = "speed" } ]
			m_localTags = [ { _class = "CStringAnimTag" m_tagID = { m_id = 7 } m_name = "fast" } ]
			""" ) );
		var file = content.Build( content.Write( "a.vanmgrph", File( Nodes(
			Node( 10, "CRootAnimNode", $"m_inputConnection = {From( 11 )}" ),
			Node( 11, "CAddAnimNode", $"m_baseInput = {From( 12, 80 )} m_additiveInput = {From( 13, 80 )}" ),
			Node( 12, "CSubGraphAnimNode", "m_subGraphFilename = \"faster.vsubgrph\"" + Inputs( (50, From( 14 )) ) ),
			Node( 13, "CSubGraphAnimNode", "m_subGraphFilename = \"Faster.vsubgrph\"" + Inputs( (50, From( 14 )) ) ),
			Node( 14, "CSequenceAnimNode", "m_sequenceName = \"walk\"" ),
			Node( 15, "CCommentAnimNode" ) ) + """

			m_pParameterList = { _class = "CAnimParameterList" m_Parameters = [ { _class = "CFloatAnimParameter" m_id = { m_id = 5 } m_name = "mine" } ] }
			""" ) ) );

		var graph = Graph( file );
		Assert.AreEqual( 5, graph.Get( "m_nodeManager" ).GetArray( "m_nodes" ).Count );
		var add = Input( graph, Final( graph ) );
		var (one, other) = (Input( graph, add, "m_baseInput" ), Input( graph, add, "m_additiveInput" ));
		Assert.AreEqual( "CSpeedScaleAnimNode3", one.GetString( "m_sName" ) );
		Assert.AreEqual( "CSpeedScaleAnimNode3", other.GetString( "m_sName" ) );
		Assert.AreNotSame( one, other );
		Assert.AreEqual( "walk", Input( graph, one ).GetString( "m_sequenceName" ) );
		Assert.AreSame( Input( graph, one ), Input( graph, other ) );

		CollectionAssert.AreEqual( new[] { "mine", "speed" }, graph.Get( "m_pParameterList" ).GetArray( "m_Parameters" ).Select( x => x.GetString( "m_name" ) ).ToArray() );
		Assert.AreEqual( "fast", graph.Get( "m_pTagManager" ).GetArray( "m_tags" ).Single().GetString( "m_name" ) );
		StringAssert.Contains( Encoding.UTF8.GetString( file.Block( "RERL" ) ), "faster.vsubgrph\0" );
	}

	[TestMethod]
	public void OldGraphsAreBroughtUpToDate()
	{
		using var content = new TestContent();
		var graph = Graph( content.Build( content.Write( "a.vanmgrph", File( "m_nodes = [" + string.Join( ", ",
			Node( 1, "CRootAnimNode", "m_childID = { m_id = 2 }" ),
			Node( 2, "CSolveIKChainAnimNode", "m_childID = { m_id = 3 } m_IkChains = [ \"arm\" ]" ),
			Node( 3, "CSubtractAnimNode", "m_baseChildID = { m_id = 4 } m_subtractChildID = { m_id = 5 }" ),
			Node( 4, "CBlendAnimNode", "m_children = [ { m_nodeID = { m_id = 6 } m_blendValue = 1.0 } ]" ),
			Node( 5, "CSelectorAnimNode", "m_children = [ { m_id = 6 }, { m_id = 7 } ]" ),
			Node( 6, "CStateMachineAnimNode", "m_states = [ { _class = \"CAnimState\" m_childNodeID = { m_id = 7 } } ]" ),
			Node( 7, "CSequenceAnimNode" ) ) + "] m_motorList = { _class = \"CAnimMotorList\" m_motors = [ { m_name = \"run\" } ] }", Oldest ) ) ) );

		var chain = Input( graph, Final( graph ) );
		Assert.AreEqual( "arm", chain.GetArray( "m_IkChains" ).Single().GetString( "m_IkChain" ) );
		var subtract = Input( graph, chain );
		var blend = Input( graph, subtract, "m_baseInputConnection" );
		var states = Input( graph, blend.GetArray( "m_children" ).Single() );
		Assert.AreEqual( 1, blend.GetArray( "m_children" ).Single().GetFloat( "m_blendValue" ) );
		Assert.AreEqual( "CSequenceAnimNode", Input( graph, states.GetArray( "m_states" ).Single() ).GetString( "_class" ) );
		var choices = Input( graph, subtract, "m_subtractInputConnection" ).GetArray( "m_children" );
		CollectionAssert.AreEqual( new[] { 6.0, 7.0 }, choices.Select( x => x.Get( "m_nodeID" ).Get( "m_id" ).AsDouble() ).ToArray() );
		Assert.AreEqual( "run", graph.Get( "m_pMovementManager" ).Get( "m_MotorList" ).GetArray( "m_motors" ).Single().GetString( "m_name" ) );
	}

	[TestMethod]
	public void WhatIsMissingIsLeftUnconnected()
	{
		using var content = new TestContent();
		var session = content.Compile( content.Write( "a.vanmgrph", File( Nodes(
			Node( 1, "CRootAnimNode", $"m_inputConnection = {From( 2 )}" ),
			Node( 2, "CAddAnimNode", $"m_baseInput = {From( 3, 80 )} m_additiveInput = {From( 4 )}" ),
			Node( 3, "CSubGraphAnimNode", "m_subGraphFilename = \"gone.vsubgrph\"" ) ) ) ) );
		Assert.IsFalse( session.Failed );
		CollectionAssert.AreEqual( new[] { true, true }, new[] { "gone.vsubgrph", "node 4" }.Select( x => session.Messages.Any( y => y.Text.Contains( x ) ) ).ToArray() );

		var add = Find( Graph( ResourceFile.Read( session.Outputs[^1].Data ) ), 2 );
		foreach ( var input in new[] { "m_baseInput", "m_additiveInput" } ) Assert.AreEqual( uint.MaxValue, add.Get( input ).Get( "m_nodeID" ).Get( "m_id" ).AsDouble() );
	}

	[TestMethod]
	public void SaysWhatsWrongWithAGraph()
	{
		using var content = new TestContent();
		void Fails( string graph, string says )
		{
			var session = content.Compile( content.Write( "a.vanmgrph", graph ) );
			Assert.IsTrue( session.Failed, says );
			StringAssert.Contains( string.Join( "\n", session.Messages.Select( x => x.Text ) ), says );
		}

		Fails( File( Nodes() ), "no final pose" );
		Fails( File( Nodes(), Current.Replace( '5', '6' ) ), "isn't an animation graph" );
		Fails( File( "m_nodeManager = [" ), "a.vanmgrph" );
		Fails( File( Nodes( Node( 1, "CRootAnimNode", $"m_inputConnection = {From( 2 )}" ), Node( 2, "CMoverAnimNode", $"m_inputConnection = {From( 2 )}" ) ) ), "from itself" );

		// A group whose output is its input, which comes from its output
		var inside = Nodes( Node( 1, "CGroupInputAnimNode" ), Node( 2, "CGroupOutputAnimNode", Items( (70, From( 1, 60 )) ) ) );
		Fails( File( Nodes( Node( 1, "CRootAnimNode", $"m_inputConnection = {From( 2, 70 )}" ), Node( 2, "CGroupAnimNode", Inputs( (60, From( 2, 70 )) ) + inside ) ) ), "round" );

		const string Itself = "m_subGraphFilename = \"loop.vsubgrph\"";
		content.Write( "loop.vsubgrph", File( Nodes( Node( 1, "CSubGraphAnimNode", Itself ), Node( 2, "CGroupOutputAnimNode", Items( (80, From( 1, 80 )) ) ) ) ) );
		Fails( File( Nodes( Node( 1, "CRootAnimNode", $"m_inputConnection = {From( 2, 80 )}" ), Node( 2, "CSubGraphAnimNode", Itself ) ) ), "uses itself" );

		var row = Enumerable.Range( 2, 50000 ).Select( x => Node( (uint)x, "CMoverAnimNode", $"m_inputConnection = {From( (uint)x + 1 )}" ) );
		Fails( File( Nodes( [Node( 1, "CRootAnimNode", $"m_inputConnection = {From( 2 )}" ), .. row] ) ), "in a row" );
	}
}
