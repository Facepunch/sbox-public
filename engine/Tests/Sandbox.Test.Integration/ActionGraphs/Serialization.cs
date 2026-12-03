using Facepunch.ActionGraphs;
using Sandbox.ActionGraphs;
using System;

namespace ActionGraphTests;

[AssetType( Name = "Example", Extension = "example" )]
public class ExampleResource : GameResource
{
	public Func<Task> DoSomething { get; set; }
}

[TestClass]
public class SerializationTest : ActionGraphTestBase
{
	private Func<Task> CreateHelloWorldGraph()
	{
		var graph = ActionGraph.CreateDelegate<Func<Task>>( Nodes );
		var start = graph.Graph.InputNode!;
		var log = graph.Graph.AddNode( LogNodes.Info );

		log.Inputs.Signal.SetLink( start.Outputs.Signal );
		log.Inputs["format"].Value = "Hello, {0}!";
		log.Inputs["args"].Value = new object[] { "World" };

		return graph;
	}

	[TestMethod]
	public async Task SerializeSimple()
	{
		var resource = new ExampleResource { DoSomething = CreateHelloWorldGraph() };
		var json = Json.SerializeAsObject( resource ).ToJsonString( Json.options );

		Console.WriteLine( json );

		resource.DoSomething = null;

		Json.DeserializeToObject( resource, json );

		await resource.DoSomething!();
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
