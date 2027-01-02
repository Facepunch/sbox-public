using Sandbox.Engine;
using Sandbox.Utility;
using System.Reflection;

namespace Sandbox;


partial class Command
{
	internal static Connection Caller { get; set; }

	public string Name { get; set; }
	public string Help { get; set; }

	public bool IsConCommand { get; set; }
	public bool IsVariable => !IsConCommand;

	/// <summary>
	/// Saved into config file
	/// </summary>
	public bool IsSaved { get; set; }

	/// <summary>
	/// If true then this cannot be interacted with via game code
	/// </summary>
	public bool IsProtected { get; set; }

	/// <summary>
	/// If true then this command can only be run on the server
	/// </summary>
	public bool IsServer { get; set; }

	/// <summary>
	/// If true then this command can only be run by a server administrator
	/// </summary>
	public bool IsAdmin { get; set; }

	/// <summary>
	/// Server value is replicated to clients
	/// </summary>
	public bool IsReplicated { get; set; }

	/// <summary>
	/// Not visible in auto complete and find
	/// </summary>
	public bool IsHidden { get; set; }

	/// <summary>
	/// Client values are sent to the server, accessible via Connection userinfo
	/// </summary>
	public bool IsUserInfo { get; set; }

	/// <summary>
	/// Can't access unless sv_cheats is 1
	/// </summary>
	public bool IsCheat { get; set; }

	public float? MinValue { get; set; }
	public float? MaxValue { get; set; }

	public virtual string Value { get; set; }
	public virtual string DefaultValue => default;

	public virtual bool IsFromAssembly( Assembly assembly ) => false;

	public virtual void Run( string args ) { }

	public virtual void Save() { }

	public virtual bool TryLoad( out string loaded )
	{
		loaded = null;
		return false;
	}

	public virtual string BuildDescription()
	{
		if ( IsConCommand )
		{
			return Help; // todo - command line arguments auto
		}

		return $"\"{Value}\" - Default: \"{DefaultValue}\" - {Help}";
	}

	/// <summary>
	/// If we have a command line version of the command then set it and return true
	/// </summary>
	public bool SetVariableFromCommandLine()
	{
		if ( !IsVariable ) return false;

		var value = CommandLine.GetSwitch( "+" + Name, null );
		if ( value is null ) return false;

		Value = value.TrimQuoted();
		return true;
	}
}


partial class ManagedCommand : Command
{
	internal ConVarAttribute attribute;
	internal MemberInfo member;
	internal Assembly assembly;
	CookieContainer cookies;
	bool _isMenu;

	internal ParameterInfo[] parameters = [];

	private string _defaultValue;
	public override string DefaultValue => _defaultValue;

	public ManagedCommand( Assembly assembly, MemberInfo member, ConVarAttribute attribute, CookieContainer cookies = null )
	{
		this.attribute = attribute;
		this.assembly = assembly;
		this.member = member;
		this.cookies = cookies;

		if ( member is MethodInfo method )
		{
			parameters = method.GetParameters();
		}

		Name = attribute.Name;
		Help = attribute.Help ?? "No description";
		IsConCommand = attribute is ConCmdAttribute;
		IsHidden = attribute.Flags.Contains( ConVarFlags.Hidden );
		IsServer = attribute.Flags.Contains( ConVarFlags.Server );
		IsAdmin = attribute.Flags.Contains( ConVarFlags.Admin );
		IsProtected = attribute.Flags.Contains( ConVarFlags.Protected );
		IsCheat = attribute.Flags.Contains( ConVarFlags.Cheat );
		_isMenu = attribute.Context == "menu";

		//
		// Set up default value if we have one
		//
		var type = member is PropertyInfo pi ? pi.PropertyType : member.DeclaringType;

		var defaultValue = member.GetCustomAttribute<DefaultValueAttribute>()?.Value;
		var isReplicated = attribute.Flags.Contains( ConVarFlags.Replicated );

		using ( OwnerScope() )
		{
			_defaultValue = defaultValue?.ToString()
				?? ReadInitialValue()
				?? (type.IsValueType ? Activator.CreateInstance( type )?.ToString() : null);
		}

		// Property initializers have already run, so whatever it holds now is the default. Not for
		// replicated convars though - reading one goes through the string table, so we'd risk
		// baking the host's current value in as our default
		string ReadInitialValue()
		{
			if ( member is not PropertyInfo || isReplicated ) return null;

			try
			{
				return Value;
			}
			catch ( Exception e )
			{
				// Addon code owns these getters, one throwing can't stop the ConVar registering
				Log.Warning( e, $"Couldn't read the default value of {Name}" );
				return null;
			}
		}

		if ( attribute is ConVarAttribute cv )
		{
			IsSaved = cv.Saved;
			MinValue = cv.MinValue;
			MaxValue = cv.MaxValue;
			IsReplicated = isReplicated;
			IsUserInfo = cv.Flags.Contains( ConVarFlags.UserInfo );
		}

		if ( string.IsNullOrWhiteSpace( Name ) )
		{
			Name = member.Name;
		}

		// Names should be ascii letter digits only, definitely no spaces, semicolons or quotes
		if ( !Name.All( x => char.IsAsciiLetterOrDigit( x ) || x == '_' || x == '.' || x == '-' ) )
		{
			throw new ArgumentException( $"Console name \"{Name}\" is invalid, it should only contain ascii letters, digits or underscores." );
		}

		if ( string.IsNullOrWhiteSpace( Help ) )
		{
			var info = DisplayInfo.ForMember( member );
			Help = info.Description;
		}

		_autoComplete = member.GetCustomAttribute<ConCmdAttribute.AutoCompleteProviderAttribute>();
	}

	GlobalContext.GlobalContextScope OwnerScope() => _isMenu ? GlobalContext.MenuScope() : GlobalContext.GameScope();

	/// <summary>
	/// The host can run every admin command. Anyone else needs the "admin" claim, or a claim with the command's name,
	/// in the server's config/users.json (see <see cref="Connection.HasPermission"/>).
	/// </summary>
	bool CanRunAdmin( Connection caller )
	{
		return caller.IsHost || caller.HasPermission( "admin" ) || caller.HasPermission( Name );
	}

	public override void Run( string argstring )
	{
		using var contextLocal = OwnerScope();
		using var menuScope = _isMenu ? IMenuDll.Current?.PushScope() : null;
		using var gameScope = _isMenu ? default : IGameInstanceDll.Current?.PushScope() ?? default;

		var caller = Caller ?? Connection.Local;

		if ( IsAdmin && !CanRunAdmin( caller ) )
		{
			caller.SendLog( LogLevel.Warn, "You are not allowed to run this command." );
			return;
		}

		//
		// Console command
		// 
		if ( member is MethodInfo method )
		{
			if ( method == null )
				throw new Exception( "ConsoleCommand is not a Method" );

			var callargs = new object[parameters.Length];
			var args = argstring.SplitQuotesStrings();
			var argsCount = args?.Length ?? 0;
			var parameterStartIndex = 0;
			var paramCount = parameters.Length;

			if ( paramCount > 0 && parameters[0].ParameterType == typeof( Connection ) )
			{
				parameterStartIndex = 1;
				paramCount--;
				callargs[0] = caller;
			}

			int argIndex = 0;
			for ( int i = parameterStartIndex; i < parameters.Length; i++ )
			{
				var param = parameters[i];

				if ( param.ParameterType.IsArray && param.GetCustomAttribute<ParamArrayAttribute>() != null )
				{
					var elemType = param.ParameterType.GetElementType();
					var srcValues = (args?.Skip( argIndex ) ?? Enumerable.Empty<string>())
						.Select( x => x.ToType( elemType ) )
						.ToArray();

					var paramsArray = Array.CreateInstance( elemType, srcValues.Length );

					Array.Copy( srcValues, paramsArray, srcValues.Length );

					callargs[i] = paramsArray;
					break;
				}

				if ( argIndex < argsCount )
				{
					callargs[i] = args[argIndex].ToType( param.ParameterType );
					argIndex++;
					continue;
				}

				if ( parameters[i].HasDefaultValue )
				{
					callargs[i] = param.DefaultValue;
					continue;
				}

				Log.Warning( $"Not enough arguments for command \"{Name}\"! Expected {paramCount}, got {argsCount}." );
				return;
			}

			try
			{
				method.Invoke( null, callargs );
				return;
			}
			catch ( Exception e )
			{
				Log.Error( e.InnerException, $"Exception when calling command \"{Name}\"" );
				return;
			}
		}

		//
		// Console variable
		//
		if ( member is PropertyInfo propertyInfo )
		{
			if ( argstring == null )
				return;

			Value = argstring;
			return;
		}

		return;
	}

	public override string Value
	{
		get
		{
			if ( member is PropertyInfo propertyInfo )
			{
				using var scope = OwnerScope();
				return propertyInfo.GetValue( null )?.ToString();
			}

			return null;
		}

		set
		{
			if ( member is not PropertyInfo propertyInfo )
			{
				Log.Warning( $"Setting {Name} and it's not a variable" );
				return;
			}

			using var scope = OwnerScope();

			var oldValue = propertyInfo.GetValue( null );
			var newValue = value.ToType( propertyInfo.PropertyType );

			if ( newValue is float f )
			{
				if ( MinValue.HasValue ) f = Math.Max( f, MinValue.Value );
				if ( MaxValue.HasValue ) f = Math.Min( f, MaxValue.Value );
				newValue = f;
			}
			else if ( newValue is int i )
			{
				if ( MinValue.HasValue ) i = Math.Max( i, (int)MinValue.Value );
				if ( MaxValue.HasValue ) i = Math.Min( i, (int)MaxValue.Value );
				newValue = i;
			}

			if ( object.Equals( newValue, oldValue ) )
				return;

			propertyInfo.SetValue( null, newValue );
			ConVarSystem.Changed();

			Save();
		}
	}

	public override bool IsFromAssembly( Assembly assembly ) => assembly == this.assembly;

	internal bool IsGameSetting => !_isMenu && attribute.Flags.Contains( ConVarFlags.GameSetting );

	ConCmdAttribute.AutoCompleteProviderAttribute _autoComplete;

	/// <summary>
	/// Up to <paramref name="count"/> suggested values for the first argument, from its
	/// <see cref="ConCmdAttribute.AutoCompleteProviderAttribute{T}"/>. Null if it has none.
	/// </summary>
	public virtual ConCmdAttribute.AutoCompleteResult[] GetAutoComplete( string partial, int count )
	{
		if ( _autoComplete is null ) return null;

		try
		{
			using ( OwnerScope() )
				return _autoComplete.GetAutoComplete( partial )?.Take( count ).ToArray();
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't complete {Name}: {e.Message}" );
			return null;
		}
	}

	/// <summary>
	/// Saved variables the editor keeps its own copy of. The standalone game and the editor share the engine's saved
	/// variables, but only the game offers a master volume - so a volume of 0 set there silenced the editor, with nothing
	/// in the editor to turn it back up.
	/// </summary>
	static readonly HashSet<string> EditorOwnedVariables = new( StringComparer.OrdinalIgnoreCase ) { "volume" };

	string CookieKey => Application.IsEditor && EditorOwnedVariables.Contains( Name ) ? $"editor.convar.{Name}" : $"convar.{Name}";

	public override bool TryLoad( out string loaded )
	{
		loaded = default;
		if ( !IsSaved ) return false;
		if ( cookies == null ) return false;

		return cookies.TryGetString( CookieKey, out loaded );
	}

	public override void Save()
	{
		if ( !IsSaved ) return;
		if ( cookies == null ) return;
		cookies.SetString( CookieKey, Value );
	}
}
