namespace SceneTests;

[TestClass]
public class SceneObjectLinkTests
{
	[TestMethod]
	public void ChildLeavesItsOldParent()
	{
		var world = new SceneWorld();
		try
		{
			var first = new SceneCustomObject( world );
			var second = new SceneCustomObject( world );
			var child = new SceneCustomObject( world );

			first.AddChild( "child", child );
			second.AddChild( "child", child );
			Assert.AreEqual( second, child.Parent );

			// If the first parent still listed the child, this would clear the link the second parent relies on
			first.RemoveChild( child );
			Assert.AreEqual( second, child.Parent );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void OnlyTheParentCanRemoveAChild()
	{
		var world = new SceneWorld();
		try
		{
			var parent = new SceneCustomObject( world );
			var other = new SceneCustomObject( world );
			var child = new SceneCustomObject( world );

			parent.AddChild( "child", child );
			other.AddChild( "other", new SceneCustomObject( world ) );

			other.RemoveChild( child );
			Assert.AreEqual( parent, child.Parent );

			// Never had a parent or a child
			other.RemoveChild( new SceneCustomObject( world ) );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void ParentLoopsAreRefused()
	{
		var world = new SceneWorld();
		try
		{
			var first = new SceneCustomObject( world );
			var second = new SceneCustomObject( world );

			first.AddChild( "self", first );
			Assert.IsNull( first.Parent );

			first.AddChild( "second", second );
			second.AddChild( "first", first );
			Assert.AreEqual( first, second.Parent );
			Assert.IsNull( first.Parent );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void ParentInAnotherWorldIsRefused()
	{
		var world = new SceneWorld();
		var otherWorld = new SceneWorld();
		try
		{
			var parent = new SceneCustomObject( world );
			var child = new SceneCustomObject( otherWorld );

			parent.AddChild( "child", child );
			Assert.IsNull( child.Parent );
		}
		finally
		{
			world.Delete();
			otherWorld.Delete();
		}
	}

	[TestMethod]
	public void WorldDeleteWithLinkedObjects()
	{
		var world = new SceneWorld();
		var parent = new SceneCustomObject( world );
		var child = new SceneCustomObject( world );
		var grandchild = new SceneCustomObject( world );

		parent.AddChild( "child", child );
		child.AddChild( "grandchild", grandchild );
		child.Delete();

		world.Delete();
		NativeEngine.CSceneSystem.PerformEndOfFrameDeletes();
	}
}
