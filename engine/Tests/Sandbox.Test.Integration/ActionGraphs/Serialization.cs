using Facepunch.ActionGraphs;
using Sandbox.ActionGraphs;
using System;

namespace ActionGraphTests;

[AssetType( Name = "Example", Extension = "example" )]
public class ExampleResource : GameResource
{
	public Func<Task> DoSomething { get; set; }
}

[Expose]
public static class SerializationTestFixtures
{
	public static int? CapturedValue;

	[ActionGraphNode( "test.serialization.capture" )]
	public static void Capture( int value ) => CapturedValue = value;
}

[TestClass]
public class SerializationTest : ActionGraphTestBase
{
	private Func<Task> CreateCaptureGraph()
	{
		var graph = ActionGraph.CreateDelegate<Func<Task>>( Nodes );
		var start = graph.Graph.InputNode!;
		var capture = graph.Graph.AddNode( Nodes.Get( "test.serialization.capture" ) );

		capture.Inputs.Signal.SetLink( start.Outputs.Signal );
		capture.Inputs["value"].Value = 42;

		return graph;
	}

	[TestMethod]
	public async Task SerializeSimple()
	{
		SerializationTestFixtures.CapturedValue = null;
		var resource = new ExampleResource { DoSomething = CreateCaptureGraph() };
		var json = Json.SerializeAsObject( resource ).ToJsonString( Json.options );

		resource.DoSomething = null;

		Json.DeserializeToObject( resource, json );

		Assert.IsNotNull( resource.DoSomething );
		Assert.IsNull( SerializationTestFixtures.CapturedValue );
		await resource.DoSomething!();
		Assert.AreEqual( 42, SerializationTestFixtures.CapturedValue );
	}

	/// <summary>
	/// Control case to complement <see cref="ScriptDeserialization_Disabled"/>.
	/// </summary>
	[TestMethod]
	public void ScriptDeserialization_Enabled()
	{
		Json.Deserialize<Action>( "{}" );
	}

	/// <summary>
	/// ActionGraph deserialization is rejected when inside a <see cref="Json.DisableScriptDeserialization"/> block.
	/// </summary>
	[TestMethod]
	public void ScriptDeserialization_Disabled()
	{
		using ( Json.DisableScriptDeserialization() )
		{
			Assert.ThrowsException<Exception>( () => Json.Deserialize<Action>( "{}" ) );
		}
	}
}
