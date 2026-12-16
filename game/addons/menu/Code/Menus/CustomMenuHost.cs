using System;
using Sandbox;
using Sandbox.UI;

namespace MenuProject.Menus;

/// <summary>
/// Holds the selected alternative menu and recreates it when the setting changes.
/// </summary>
public sealed class CustomMenuHost : Panel
{
	string _id;

	public CustomMenuHost()
	{
		Style.Position = PositionMode.Absolute;
		Style.Width = Length.Percent( 100 );
		Style.Height = Length.Percent( 100 );
	}

	public override void Tick()
	{
		base.Tick();
		if ( _id == MenuRegistry.Current ) return;

		_id = MenuRegistry.Current;
		DeleteChildren( true );

		try
		{
			var menu = MenuRegistry.Create( _id );
			if ( menu is null ) return;

			menu.Parent = this;
			menu.AddClass( "custom-menu" );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Menu {_id} failed to load" );
			MenuRegistry.Current = MenuRegistry.Original;
		}
	}
}
