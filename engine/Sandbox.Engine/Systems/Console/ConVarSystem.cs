using Sandbox.Network;
using System.Reflection;
using System.Threading;

namespace Sandbox;

internal static partial class ConVarSystem
{
	public delegate void ConVarChangedDelegate( Command command, string oldValue );

	/// <summary>
	/// The ConVar that decides whether cheat ConVars are allowed to be changed.
	/// </summary>
	internal const string CheatsVariableName = "sv_cheats";

	/// <summary>
	/// Called when the ConVar is changed.
	/// </summary>
	public static ConVarChangedDelegate ConVarChanged { get; set; }

	/// <summary>
	/// Changes each time a command is added or removed or a ConVar's value changes, so what's read from the ConVars (the
	/// local connection's user data) is read again only when it may differ.
	/// </summary>
	internal static int Version => version;
	static int version;

	internal static void Changed() => Interlocked.Increment( ref version );

	internal static readonly Dictionary<string, Command> Members = new( StringComparer.OrdinalIgnoreCase );
	internal static readonly Dictionary<string, CookieContainer> CookieContainers = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A saved convar's value before its assembly is added (<see cref="AddAssembly"/>): from the command line, else its
	/// cookie in <paramref name="cookies"/>. Null if neither has one. Main thread.
	/// </summary>
	internal static string GetValueBeforeLoad( string name, string cookies )
	{
		var value = Utility.CommandLine.GetSwitch( "+" + name, null );
		if ( value is not null ) return value.TrimQuoted();
		return GetCookies( cookies ).TryGetString( $"convar.{name}", out var saved ) ? saved : null;
	}

	static CookieContainer GetCookies( string name )
	{
		if ( CookieContainers.TryGetValue( name, out var cookies ) ) return cookies;

		cookies = new( $"convar/{name}" );
		CookieContainers[name] = cookies;
		return cookies;
	}

	/// <summary>
	/// Add this assembly to the console library, which will scan it for console commands and make them available.
	/// </summary>
	internal static void AddAssembly( Assembly assembly, string cookies, string context = null )
	{
		if ( assembly == null )
			return;

		// Reading attributes for every member is slow, so do the scan in parallel and register in the original order.
		var candidates = assembly.GetTypes()
			.AsParallel()
			.AsOrdered()
			.SelectMany( t => t.GetMembers( BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public )
				.Select( member =>
				{
					try
					{
						return (member, attribute: member.GetCustomAttribute<ConVarAttribute>());
					}
					catch ( Exception e )
					{
						Log.Error( e );
						return (member, attribute: (ConVarAttribute)null);
					}
				} )
				.Where( x => x.attribute is not null ) )
			.ToArray();

		foreach ( var (member, attribute) in candidates )
		{
			if ( attribute.Context != context ) continue;

			try
			{
				if ( member is PropertyInfo prop )
				{
					var get = prop.GetGetMethod( true );
					var set = prop.GetSetMethod( true );

					if ( get == null || set == null )
						continue;

					if ( !get.IsStatic )
						continue;

					AddConVar( new ManagedCommand( assembly, member, attribute, GetCookies( cookies ) ) );
				}

				if ( member is MethodInfo method )
				{
					if ( !method.IsStatic )
						continue;

					AddCommand( new ManagedCommand( assembly, member, attribute, GetCookies( cookies ) ) );
				}
			}
			catch ( Exception e )
			{
				Log.Error( e );
			}
		}
	}

	/// <summary>
	/// Remove this assembly and its console commands.
	/// </summary>
	internal static void RemoveAssembly( Assembly assembly )
	{
		if ( assembly == null )
			return;

		foreach ( var (name, member) in Members.Where( x => x.Value.IsFromAssembly( assembly ) ).ToArray() )
		{
			RememberValue( member );
			Members.Remove( name );
		}

		Changed();
	}

	/// <summary>
	/// Add this command to the library. Any existing commands named the same will be over-written.
	/// </summary>
	internal static void AddCommand( Command command )
	{
		if ( Members.TryAdd( command.Name, command ) )
		{
			Changed();
			return;
		}

		Log.Warning( $"Command {command.Name} already exists - not overwriting ({Members[command.Name].Help})" );
	}

	/// <summary>
	/// Add this ConVar to the library. Any existing commands named the same will be over-written.
	/// </summary>
	internal static void AddConVar( Command command )
	{
		if ( !Members.TryAdd( command.Name, command ) )
		{
			Log.Warning( $"Convar {command.Name} already exists - not overwriting" );
			return;
		}

		Changed();

		if ( command.MinValue.HasValue && command.MaxValue.HasValue && command.MinValue > command.MaxValue )
			(command.MinValue, command.MaxValue) = (command.MaxValue, command.MinValue);

		// Load it from cookies
		if ( command.TryLoad( out var loadedValue ) )
		{
			command.Value = loadedValue;
		}

		// Set it from command line
		command.SetVariableFromCommandLine();

		// This is a convar that was added before, maybe a hotload, set it
		if ( TryGetRememberedValue( command.Name, out var rememberedValue ) )
		{
			command.Value = rememberedValue;
		}

		// Cookies, the command line and hotloads can all bring back a value we're not allowed to set
		if ( command.IsCheat && command.DefaultValue is not null && !Game.CheatsEnabled )
		{
			command.Value = command.DefaultValue;
		}
	}

	internal static Command Find( string name )
	{
		return Members.GetValueOrDefault( name );
	}

	//
	// We want to remember ConVar values between hotloads
	//
	static readonly Dictionary<string, string> RememberedConVarValues = new();

	private static void RememberValue( Command var )
	{
		if ( !var.IsVariable ) return;

		var value = GetValue( var.Name, null, false );
		if ( value == null ) return;

		RememberedConVarValues[var.Name] = value;
	}

	private static bool TryGetRememberedValue( string member, out string val )
	{
		return RememberedConVarValues.TryGetValue( member, out val );
	}

	internal static void ClearRememberedValues()
	{
		RememberedConVarValues.Clear();
	}

	/// <summary>
	/// Get a ConVar value as a string.
	/// </summary>
	public static string GetValue( string name, string defaultValue, bool allowEngineVariable )
	{
		var cmd = Find( name );

		if ( cmd is null ) return defaultValue;
		if ( !cmd.IsVariable ) return defaultValue;
		if ( !allowEngineVariable && cmd.IsProtected ) return defaultValue;

		return cmd.Value;
	}

	/// <summary>
	/// Counts up whenever a convar is set or a command run through here, and whenever native changes one of its own (cfg
	/// exec, its console, video settings applied natively), so code that reads one every frame (its value comes back from
	/// native as a new string) can keep what it read until something changes.
	/// </summary>
	internal static int Changes => Volatile.Read( ref changes );

	static int changes;

	/// <summary>
	/// Called from native when any of its convars changes, on whichever thread set it.
	/// </summary>
	internal static void OnNativeConVarChanged() => Interlocked.Increment( ref changes );

	/// <summary>
	/// Get a ConVar value as an integer. If the ConVar value is a boolean, this will return
	/// the value in its integer form.
	/// </summary>
	public static int GetInt( string name, int defaultValue, bool allowEngineVariable )
	{
		// The default isn't made a string to be parsed back: read every frame, that was an allocation each time
		var value = GetValue( name, null, allowEngineVariable );
		if ( value is null ) return defaultValue;

		if ( bool.TryParse( value, out var boolean ) )
			return boolean ? 1 : 0;

		return int.TryParse( value, out var integer ) ? integer : defaultValue;
	}

	/// <summary>
	/// Get a ConVar value as a float.
	/// </summary>
	public static float GetFloat( string name, float defaultValue, bool allowEngineVariable )
	{
		return float.TryParse( GetValue( name, null, allowEngineVariable ), out var value ) ? value : defaultValue;
	}

	/// <summary>
	/// Try to set a ConVar. You will only be able to set variables that you have permission to set.
	/// </summary>
	public static void SetValue( string name, string value, bool allowProtected )
	{
		var cmd = Find( name );

		if ( cmd is null ) return;
		if ( !cmd.IsVariable ) return;
		if ( cmd.IsProtected && !allowProtected ) return;

		cmd.Value = value;
		Interlocked.Increment( ref changes );

		// Let the ConVar save itself, if it wants to
		cmd.Save();
	}

	/// <summary>
	/// Try to set a ConVar. You will only be able to set variables that you have permission to set.
	/// </summary>
	public static void SetInt( string name, int value, bool allowProtected )
	{
		SetValue( name, value.ToString(), allowProtected );
	}

	/// <summary>
	/// Try to set a ConVar. You will only be able to set variables that you have permission to set.
	/// </summary>
	public static void SetFloat( string name, float value, bool allowProtected )
	{
		SetValue( name, value.ToString(), allowProtected );
	}

	/// <summary>
	/// Give up cheat authority and undo anything it allowed - cheats go back off (unless this
	/// session was launched with them on) and every cheat ConVar goes back to its default.
	/// Cheat ConVars are reset either way, a new game should always start from a clean slate.
	/// </summary>
	internal static void ResetCheats()
	{
		if ( Find( CheatsVariableName ) is { } cheats )
		{
			cheats.Value = cheats.DefaultValue;

			// A dedicated server or test session launched with +sv_cheats 1 meant it
			cheats.SetVariableFromCommandLine();
		}

		// Changing sv_cheats above only queues a notification for next frame, which might never
		// come if we're shutting down - so do it now. Running twice is harmless.
		ResetCheatConVars();
	}

	/// <summary>
	/// Reset every cheat ConVar to its default. A cheat can only be changed while cheats are on,
	/// but nothing stops the value outliving that authority - so call this whenever it's lost.
	/// </summary>
	internal static void ResetCheatConVars()
	{
		// sv_cheats is not itself a cheat ConVar, so this can never recurse
		foreach ( var convar in Members.Values.Where( x => x.IsVariable && x.IsCheat ).ToArray() )
		{
			// No known default, leave it alone rather than guessing
			if ( convar.DefaultValue is null ) continue;

			try
			{
				convar.Value = convar.DefaultValue;
			}
			catch ( Exception e )
			{
				// One addon's setter throwing can't leave every other cheat switched on
				Log.Warning( e, $"Couldn't reset cheat ConVar {convar.Name}" );
			}
		}
	}

	/// <summary>
	/// Save all the convars.
	/// </summary>
	[ConCmd( "convars_save", ConVarFlags.Protected )]
	public static void SaveAll()
	{
		foreach ( var convar in Members.Values )
		{
			if ( convar.IsConCommand ) continue;
			if ( !convar.IsSaved ) continue;

			convar.Save();
		}

		foreach ( var container in CookieContainers.Values )
		{
			container.Save();
		}
	}

	/// <summary>
	/// Run a single command. [command] [args]
	/// </summary>
	internal static void RunSingle( string v, bool allowProtected = true )
	{
		var parts = v.Split( ' ', 2, StringSplitOptions.RemoveEmptyEntries );

		if ( !Members.TryGetValue( parts[0], out var command ) )
		{
			Log.Warning( $"Unknown Command '{parts[0]}'" );
			return;
		}

		if ( !allowProtected && command.IsProtected )
		{
			Log.Warning( $"Can't run protected command '{command.Name}'" );
			return;
		}

		var hasArguments = parts.Length > 1;

		if ( !hasArguments && command.IsVariable )
		{
			Log.Info( $"{command.Name} - {command.BuildDescription()}" );
			return;
		}

		if ( command.IsCheat && !Game.CheatsEnabled )
		{
			Log.Info( "Cheats are not enabled on the server." );
			return;
		}

		var args = string.Join( " ", parts.Skip( 1 ) );

		if ( command.IsVariable )
		{
			command.Value = args.SplitQuotesStrings()[0];
			Interlocked.Increment( ref changes );
			return;
		}

		if ( Networking.IsActive && !Networking.IsHost && (command.IsServer || command.IsAdmin) )
		{
			var msg = new ServerCommand { Command = command.Name, Args = args };
			Connection.Host?.SendMessage( msg, NetFlags.Reliable );
			return;
		}

		command.Run( args );
		Interlocked.Increment( ref changes );
	}

	/// <summary>
	/// Run a potential string of commands, separated by newlines or ;
	/// </summary>
	internal static void Run( string v, bool allowProtected = true )
	{
		ThreadSafe.AssertIsMainThread();

		if ( string.IsNullOrWhiteSpace( v ) ) return;

		foreach ( var part in SplitCommands( v ) )
		{
			if ( string.IsNullOrWhiteSpace( part ) ) continue;

			RunSingle( part, allowProtected );
		}
	}

	/// <summary>
	/// Split a command string on ';' and '\n', but respect quoted sections.
	/// </summary>
	internal static IEnumerable<string> SplitCommands( string input )
	{
		var inQuotes = false;
		int start = 0;

		for ( var i = 0; i < input.Length; i++ )
		{
			var c = input[i];

			if ( c == '\\' && i + 1 < input.Length )
			{
				i++;
				continue;
			}

			if ( c == '"' )
			{
				inQuotes = !inQuotes;
				continue;
			}

			if ( inQuotes || (c != ';' && c != '\n') )
				continue;

			yield return input.Substring( start, i - start );
			start = i + 1;
		}

		if ( start < input.Length )
		{
			yield return input[start..];
		}
	}

	/// <summary>
	/// Should be called any time a ConVar is changed. This should be called from two places, the managed side and the native side.
	/// Managed side comes from when the property value actually changes. The native side comes from a on change callback.
	/// CAVEAT: This will only get called for ConVars that use CODEGEN!
	/// </summary>
	internal static void OnConVarChanged<T>( string name, T value, T previous )
	{
		Changed();
		if ( Members.TryGetValue( name, out var command ) )
		{
			MainThread.Queue( () => InvokeConVarChanged( command, previous?.ToString() ) );
		}
	}

	internal static void InvokeConVarChanged( Command command, string oldValue )
	{
		if ( command.IsUserInfo && Networking.IsActive )
		{
			if ( !Networking.IsHost )
			{
				var msg = new UserInfoUpdate { Command = command.Name, Value = command.Value };
				Connection.Host?.SendMessage( msg, NetFlags.Reliable );
			}
			else
			{
				Connection.Local?.SetUserData( command.Name, command.Value );
			}
		}

		// Losing cheat authority has to undo everything cheats let you change
		if ( command.Name.Equals( CheatsVariableName, StringComparison.OrdinalIgnoreCase ) && !Game.CheatsEnabled )
		{
			ResetCheatConVars();
		}

		ConVarChanged?.Invoke( command, oldValue );
	}
}
