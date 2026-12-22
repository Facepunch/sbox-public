namespace SceneTests.Components;

public partial class PlayerControllerTest
{
	[TestMethod]
	public void InitiallyDisabledInputPreservesCustomInteraction()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var player = CreatePlayer( scene, Vector3.Zero );
			player.UseCameraControls = false;
			Assert.IsFalse( player.UseInputControls );
			var target = scene.CreateObject().Components.Create<InputPressable>();
			player.Hovered = target;
			player.StartPressing( target );
			player.Tooltips.Add( new Component.IPressable.Tooltip( "Custom use", "", "" ) );

			scene.GameTick( 1.0 / 60 );

			Assert.AreSame( target, player.Pressed );
			Assert.AreSame( target, player.Hovered );
			Assert.AreEqual( 1, player.Tooltips.Count );
			Assert.AreEqual( 0, target.Releases );
			Assert.AreEqual( 0, target.Blurs );
		}
		finally
		{
			scene.Destroy();
		}
	}

	public sealed class InputPressable : Component, Component.IPressable
	{
		public int Presses, Releases, Blurs;
		public bool Press( Component.IPressable.Event e ) { Presses++; return true; }
		public void Release( Component.IPressable.Event e ) => Releases++;
		public void Blur( Component.IPressable.Event e ) => Blurs++;
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void DisablingDefaultControlsReleasesInteractionOnce( bool disableLook )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var player = CreatePlayer( scene, Vector3.Zero );
			player.UseCameraControls = false;
			player.UseInputControls = true;
			player.UseLookControls = true;
			scene.GameTick( 1.0 / 60 );
			var target = scene.CreateObject().Components.Create<InputPressable>();
			player.Hovered = target;
			player.StartPressing( target );
			player.Tooltips.Add( new Component.IPressable.Tooltip( "Use", "", "" ) );
			Assert.AreEqual( 1, target.Presses );

			if ( disableLook ) player.UseLookControls = false;
			else player.UseInputControls = false;
			scene.GameTick( 1.0 / 60 );

			Assert.IsNull( player.Pressed );
			Assert.IsNull( player.Hovered );
			Assert.AreEqual( 0, player.Tooltips.Count );
			Assert.AreEqual( 1, target.Releases );
			Assert.AreEqual( 1, target.Blurs );

			// A custom input scheme can start a new interaction while defaults stay disabled.
			player.Hovered = target;
			player.StartPressing( target );
			player.Tooltips.Add( new Component.IPressable.Tooltip( "Custom use", "", "" ) );
			scene.GameTick( 1.0 / 60 );
			Assert.AreSame( target, player.Pressed );
			Assert.AreSame( target, player.Hovered );
			Assert.AreEqual( 1, player.Tooltips.Count );
			Assert.AreEqual( 1, target.Releases, "Cleanup must not repeat release callbacks." );
			Assert.AreEqual( 1, target.Blurs );
		}
		finally
		{
			scene.Destroy();
		}
	}
}
