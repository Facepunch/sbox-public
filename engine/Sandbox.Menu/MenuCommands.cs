using System;
using NativeEngine;
using Sandbox.Engine;
using Sandbox.Modals;

namespace Sandbox;

/// <summary>
/// Console commands for the built-in menu.
/// </summary>
public static class MenuCommands
{
	const string PauseMenuCommand = "gameinfo";

	/// <summary>
	/// The shortcut that the engine handles even if the game consumes Escape.
	/// </summary>
	public static string GetPauseMenuShortcut()
	{
		if ( Application.IsEditor ) return "Shift+Escape";

		for ( var key = ButtonCode.KEY_F1; key <= ButtonCode.KEY_F12; key++ )
		{
			if ( string.Equals( KeyBindings.GetBinding( key ).Trim(), PauseMenuCommand, StringComparison.OrdinalIgnoreCase ) )
				return KeyTranslation.CodeToString( key );
		}

		return null;
	}

	/// <summary>
	/// F1 by default - the pause menu, the same one Escape opens, and closes it again. Unlike Escape
	/// the game can't take it for itself, so there's always a way to it. Still called gameinfo so
	/// the key bindings people already have keep working.
	/// </summary>
	[MenuConCmd( PauseMenuCommand, ConVarFlags.Protected )]
	public static void OpenPauseMenu()
	{
		if ( string.IsNullOrEmpty( Application.GameIdent ) )
		{
			Log.Info( "Couldn't open gameinfo - not in a game." );
			return;
		}

		IModalSystem.Current?.PauseMenu();
	}
}
