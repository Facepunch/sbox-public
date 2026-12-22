using Sandbox.UI;
using System.Collections.Generic;

namespace UITests;

[TestClass, DoNotParallelize]
public class PanelContextTests
{
	sealed class Host : IPanelOwner, IPanelContext
	{
		public IPanelContext PanelContext => this;
		public bool IsSuspended { get; set; }
		internal readonly HashSet<Panel> Panels = new();
		public void AddPanel( Panel panel ) => Assert.IsTrue( Panels.Add( panel ) );
		public void RemovePanel( Panel panel ) => Assert.IsTrue( Panels.Remove( panel ) );
	}

	[TestMethod]
	public void OwnershipReparentingAndDeletionWorkWithoutSceneTypes()
	{
		var first = new Host();
		var second = new Host { IsSuspended = true };
		var firstRoot = new Panel { HostOwner = first };
		var secondRoot = new Panel { HostOwner = second };
		var child = new Panel { Parent = firstRoot };
		try
		{
			Assert.AreSame( first, child.HostOwner );
			Assert.IsTrue( first.Panels.Contains( child ) );
			Assert.IsFalse( child.IsContextSuspended );
			child.Parent = secondRoot;
			Assert.IsFalse( first.Panels.Contains( child ) );
			Assert.IsTrue( second.Panels.Contains( child ) );
			Assert.IsTrue( child.IsContextSuspended );
			child.Delete( true );
			Assert.AreEqual( 0, second.Panels.Count );
			Assert.IsNull( child.HostOwner );
		}
		finally
		{
			firstRoot.Delete( true );
			secondRoot.Delete( true );
		}
	}
}
