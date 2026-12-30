using Sandbox.Engine;
using Sandbox.UI;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace UITests;

[TestClass]
[DoNotParallelize]
public class InspectablePanelsTests
{
	static readonly List<GlobalContext> Observed = new();

	sealed class CollidingRoot : RootPanel
	{
		public static int NextHash;
		readonly int hash = NextHash;

		public override int GetHashCode() => hash;
		public override bool Equals( object obj ) { Observed.Add( GlobalContext.Current ); return ReferenceEquals( this, obj ); }
	}

	[TestMethod]
	public void MenuRootRegistrationDoesNotCallGameEquals()
	{
		ThreadSafe.MarkMainThread();
		Observed.Clear();

		var menuRoot = new RootPanel();
		Sandbox.Internal.IPanel.InspectablePanels.Remove( menuRoot );

		CollidingRoot.NextHash = RuntimeHelpers.GetHashCode( menuRoot );
		var gameRoot = new CollidingRoot();

		using ( GlobalContext.MenuScope() )
		{
			Sandbox.Internal.IPanel.InspectablePanels.Add( menuRoot );
			Sandbox.Internal.IPanel.InspectablePanels.Remove( menuRoot );
		}

		Assert.IsFalse( Observed.Contains( GlobalContext.Menu ), "Game Equals ran in the menu context" );

		gameRoot.Delete( true );
		menuRoot.Delete( true );
	}

	/// <summary>
	/// The panel inspector outlines a panel where it's drawn, not where layout put it before an ancestor's transform.
	/// The styles are the centered row from sbox-public#752.
	/// </summary>
	[TestMethod]
	public void InspectorOutlineFollowsAncestorTransform()
	{
		var root = new RootPanel { PanelBounds = new Rect( 0, 0, 1000, 1000 ) };

		try
		{
			var row = new Panel { Parent = root };
			row.Style.Set( "position: absolute; top: 16px; left: 50%; width: 152px; height: 72px; transform: translateX(-50%);" );
			var spell = new Panel { Parent = row };
			spell.Style.Set( "position: absolute; left: 0px; top: 0px; width: 72px; height: 72px; padding: 8px;" );
			root.Layout();

			// The editor's picker finds the panel where it's drawn, the left half of the centered row
			Sandbox.Internal.IPanel picker = root;
			Assert.AreSame( spell, picker.GetPanelAt( new Vector2( 460, 52 ), true ) );

			// These are the rects the inspector outlines
			Sandbox.Internal.IPanel inspected = spell;
			AssertRect( new Rect( 424, 16, 72, 72 ), inspected.Rect );
			AssertRect( new Rect( 424, 16, 72, 72 ), inspected.OuterRect );
			AssertRect( new Rect( 432, 24, 56, 56 ), inspected.InnerRect );
			Assert.AreSame( spell, picker.GetPanelAt( inspected.Rect.Center, true ) );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// The inspector's outline bounds a rotated panel, and a scaled one inside it, where they're drawn.
	/// </summary>
	[TestMethod]
	public void InspectorOutlineBoundsRotatedAndScaledPanels()
	{
		var root = new RootPanel { PanelBounds = new Rect( 0, 0, 1000, 1000 ) };

		try
		{
			var outer = new Panel { Parent = root };
			outer.Style.Set( "position: absolute; left: 300px; top: 300px; width: 300px; height: 200px; transform: rotate(90deg);" );
			var inner = new Panel { Parent = outer };
			inner.Style.Set( "position: absolute; left: 100px; top: 70px; width: 100px; height: 60px; transform: scale(1.5);" );
			root.Layout();

			// Both are centered on 450, 400
			AssertRect( new Rect( 350, 250, 200, 300 ), ((Sandbox.Internal.IPanel)outer).Rect );
			AssertRect( new Rect( 405, 325, 90, 150 ), ((Sandbox.Internal.IPanel)inner).Rect );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// Hovering each box of the centered row from sbox-public#752 with the inspector's picker finds that box, and the
	/// outline it gives the overlay is around the cursor. Goes in through the root panels the inspector lists.
	/// </summary>
	[TestMethod]
	public void InspectorPickerOutlinesTheHoveredPanel()
	{
		var root = new RootPanel { PanelBounds = new Rect( 0, 0, 1000, 1000 ) };

		try
		{
			var row = new Panel { Parent = root };
			row.Style.Set( "position: absolute; top: 16px; left: 50%; transform: translateX(-50%); display: flex; justify-content: center; gap: 8px; pointer-events: all;" );

			var spells = new Panel[3];
			for ( int i = 0; i < spells.Length; i++ )
			{
				spells[i] = new Panel { Parent = row };
				spells[i].Style.Set( "width: 72px; height: 72px; pointer-events: all;" );
			}

			root.Layout();

			var listed = Editor.EditorUtility.GetRootPanels().Single( x => ReferenceEquals( x, root ) );

			// Three 72px boxes and two 8px gaps, centered on 500
			for ( int i = 0; i < spells.Length; i++ )
			{
				var cursor = new Vector2( 420 + i * 80, 52 );
				var hovered = listed.GetPanelAt( cursor, true, true );

				Assert.AreSame( spells[i], hovered, $"Picked at {cursor}" );
				Assert.IsTrue( hovered.Rect.IsInside( cursor ), $"The outline of box {i}, {hovered.Rect}, isn't around the cursor at {cursor}" );
				AssertRect( new Rect( 384 + i * 80, 16, 72, 72 ), hovered.Rect );
			}
		}
		finally
		{
			root.Delete( true );
		}
	}

	static void AssertRect( Rect expected, Rect actual )
	{
		Assert.AreEqual( expected.Left, actual.Left, 0.01f, $"Left of {actual}" );
		Assert.AreEqual( expected.Top, actual.Top, 0.01f, $"Top of {actual}" );
		Assert.AreEqual( expected.Width, actual.Width, 0.01f, $"Width of {actual}" );
		Assert.AreEqual( expected.Height, actual.Height, 0.01f, $"Height of {actual}" );
	}
}
