namespace Sandbox;

internal static partial class ConVarSystem
{
	/// <summary>
	/// Lists visible console variables and commands whose name or help text contains the search term.
	/// </summary>
	[ConCmd( "find", ConVarFlags.Protected )]
	public static void CmdFind( string partial )
	{
		var results = Members.Values
			.Where( x => !x.IsHidden )
			.Where( x => x.Name.Contains( partial, StringComparison.OrdinalIgnoreCase )
				|| x.Help?.Contains( partial, StringComparison.OrdinalIgnoreCase ) == true )
			.ToArray();

		foreach ( var c in results.OrderBy( x => x.Name ) )
		{
			Log.Info( $"{c.Name} - {c.BuildDescription()}" );
		}
	}

	/// <summary>
	/// Lists the console commands you can run, with their help text. On the host (or offline) that is every visible
	/// command. A client in a multiplayer game asks the host and gets the server commands it may run there.
	/// </summary>
	[ConCmd( "help", ConVarFlags.Protected | ConVarFlags.Server )]
	public static void CmdHelp( Connection caller, string filter = "" )
	{
		var text = string.Join( "\n", HelpCommands( caller, filter ).Select( x => $"{x.Name} - {x.Help}" ) );

		if ( caller is null ) Log.Info( text );
		else caller.SendLog( LogLevel.Info, text );
	}

	/// <summary>
	/// The commands <c>help</c> lists for this caller: visible commands (no cheats unless they're enabled), and for a
	/// client asking the host, only the server commands it may run.
	/// </summary>
	internal static IEnumerable<Command> HelpCommands( Connection caller, string filter )
	{
		var remote = caller is not null && !caller.IsHost;

		return Members.Values
			.Where( x => x.IsConCommand && !x.IsHidden )
			.Where( x => !x.IsCheat || Game.CheatsEnabled )
			.Where( x => !remote || (x.IsServer && !x.IsAdmin) )
			.Where( x => string.IsNullOrEmpty( filter ) || x.Name.Contains( filter, StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( x => x.Name );
	}
}
