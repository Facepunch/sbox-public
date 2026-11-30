using Facepunch.ActionGraphs;
using Sandbox.ActionGraphs;
using Sandbox.Internal;
using System.Diagnostics;

namespace ActionGraphTests;

public abstract class ActionGraphTestBase
{
	private NodeLibrary _oldNodeLibrary;

	public TypeLibrary TypeLibrary;
	public NodeLibrary Nodes => Game.NodeLibrary;
	public AddAssemblyResult AddAssemblyResult { get; private set; }

	[TestInitialize]
	public void Initialize()
	{
		TypeLibrary = SharedTypeLibrary.EngineAndTests;

		_oldNodeLibrary = Nodes;

		Game.NodeLibrary = new NodeLibrary( new TypeLoader( () => TypeLibrary ), new GraphLoader() );

		var engineNodesResult = Nodes.AddAssembly( typeof( LogNodes ).Assembly );

		foreach ( var (method, e) in engineNodesResult.Errors )
		{
			Debug.WriteLine( $"{method.ToSimpleString()}: {e}" );
		}

		Assert.IsFalse( engineNodesResult.AlreadyAdded );
		Assert.AreEqual( 0, engineNodesResult.Errors.Count );

		AddAssemblyResult = Nodes.AddAssembly( typeof( ActionGraphTestBase ).Assembly );
	}

	[TestCleanup]
	public void Cleanup()
	{
		Game.NodeLibrary = _oldNodeLibrary;
		AddAssemblyResult = null;
	}
}
