using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Facepunch.InteropGen;

/// <summary>
/// One argument (parameter, return value or variable type) and the rules for marshalling it across
/// the boundary. Each concrete type knows its managed/native type names and how to convert a value
/// <see cref="ToInterop"/> / <see cref="FromInterop"/> on each <see cref="Side"/>. Parsed from a .def
/// token by <see cref="Parse"/>.
/// </summary>
public class Arg
{
	private static readonly Dictionary<string, Func<Arg>> Builtins = new( StringComparer.OrdinalIgnoreCase )
	{
		["byte"] = () => new ArgScalar( "byte", "unsigned char" ),
		["short"] = () => new ArgScalar( "short" ),
		["ushort"] = () => new ArgScalar( "ushort", "unsigned short" ),
		["int"] = () => new ArgScalar( "int" ),
		["uint"] = () => new ArgScalar( "uint", "unsigned int" ),
		["long"] = () => new ArgScalar( "long", "int64" ),
		["ulong"] = () => new ArgScalar( "ulong", "uint64" ),
		["float"] = () => new ArgScalar( "float" ),
		["qreal"] = () => new ArgScalar( "float" ),
		["double"] = () => new ArgScalar( "double" ),
		["Guid"] = () => new ArgScalar( "Guid", "UniqueId_t" ),
		["bool"] = () => new ArgBool(),
		["intptr"] = () => new ArgPointer(),
		["void*"] = () => new ArgPointer(),
		["qicon"] = () => new ArgQIcon(),
		["qpointf"] = () => new ArgQPointF(),
		["qpoint"] = () => new ArgQPoint(),
		["qsize"] = () => new ArgQSize(),
		["qsizef"] = () => new ArgQSizeF(),
		["qcolor"] = () => new ArgQColor(),
		["qrectf"] = () => new ArgQRectf(),
		["qrect"] = () => new ArgQRectf(),
		["qstring"] = () => new ArgQString(),
		["string"] = () => new ArgString(),
		["stringtoken"] = () => new ArgStringToken(),
		["void"] = () => new ArgVoid(),
	};

	internal ArgRole Role { get; private set; }
	public bool IsSelf { get; set; }
	public virtual string Name { get; set; }

	private bool IsArray { get; set; }
	public string[] Flags { get; set; }

	/// <summary>
	/// The managed class whose helpers marshal strings across the boundary.
	/// </summary>
	internal const string StringTools = "Sandbox.Interop";

	public bool HasFlag( string flag )
	{
		return Flags != null && Flags.Contains( flag );
	}

	/// <summary>
	/// Inline returns of this type need custom conversion while the native expression is alive.
	/// </summary>
	internal virtual bool ConvertsInlineReturn => false;

	public virtual string ManagedType => "!!UNKNOWN!!";
	public virtual string NativeType => ManagedType;
	public virtual string ManagedDelegateType => ManagedType;
	public virtual string NativeDelegateType => NativeType;
	public virtual bool IsVoid => false;
	public virtual string DefaultValue => "0";
	public bool IsReturn => Role != ArgRole.Parameter;

	/// <summary>
	/// The type used in the unmanaged function-pointer signature for this argument, for the given
	/// side and direction. Defaults to ManagedDelegateType / NativeDelegateType; types with
	/// direction-sensitive marshalling (structs, handles, pointers) override this.
	/// </summary>
	public virtual string DelegateType( Side side, Dir dir )
	{
		return side == Side.Managed ? ManagedDelegateType : NativeDelegateType;
	}

	public virtual string ToInterop( Side side, string code = null )
	{
		code ??= Name;
		return code;
	}

	public virtual string FromInterop( Side side, string code = null )
	{
		code ??= Name;
		return code;
	}

	/// <summary>
	/// Parse a single argument like "int count" into an Arg.
	/// </summary>
	internal static Arg Parse( string line, ArgRole role = ArgRole.Parameter )
	{
		var tokens = Regex.Matches( line, @"CastTo\[[^\]]+\]|\S+" ).Select( x => x.Value ).ToArray();
		if ( tokens.Length == 0 )
			throw new FormatException( "Expected an argument type." );

		bool hasName = role == ArgRole.Parameter && tokens.Length > 1;
		int typeIndex = tokens.Length - (hasName ? 2 : 1);
		string type = tokens[typeIndex];
		string name = hasName ? tokens[^1] : role == ArgRole.Field ? "value" : "none";
		string[] flags = typeIndex > 0 ? tokens[..typeIndex] : null;

		if ( flags != null && flags.Distinct().Count() != flags.Length )
			throw new FormatException( "Duplicate argument modifier." );

		foreach ( string flag in flags ?? [] )
		{
			if ( (flag is "ref" or "out") && role != ArgRole.Parameter )
				throw new FormatException( $"'{flag}' requires a parameter." );

			if ( flag == "stable" && (role == ArgRole.Parameter || !type.Equals( "string", StringComparison.OrdinalIgnoreCase )) )
				throw new FormatException( "'stable' requires a string result." );

			if ( flag is "ref" or "out" or "cref" or "cast" or "asref" or "stable" )
				continue;

			if ( flag.StartsWith( "CastTo[" ) && flag.EndsWith( ']' ) && flag.Length > 8 )
				continue;

			throw new FormatException( $"Unknown argument modifier '{flag}'." );
		}

		if ( flags?.Contains( "ref" ) == true && flags.Contains( "out" ) )
			throw new FormatException( "A parameter cannot be both ref and out." );

		// A trailing [] makes it an array
		bool isArray = type.EndsWith( "[]" );
		if ( isArray )
			type = type[..^2];

		Arg arg = Builtins.TryGetValue( type, out var create ) ? create() : new ArgUnknown { Type = type };
		arg.Name = name;
		arg.Role = role;
		arg.IsArray = isArray;
		arg.Flags = flags;
		return arg is ArgUnknown ? arg : arg.Wrap( arg );
	}

	/// <summary>
	/// Wraps a call expression into the statement that returns its result, e.g.
	/// <c>funccall( args )</c> becomes <c>return funccall( args );</c>. Types that need to convert the
	/// return value (strings, structs, casts) override this.
	/// </summary>
	public virtual string ReturnWrapCall( string functionCall, Side side )
	{
		return $"return {functionCall};";
	}

	/// <summary>
	/// Parse a comma-separated parameter list into its arguments.
	/// </summary>
	internal static Arg[] ParseMany( string value )
	{
		if ( string.IsNullOrWhiteSpace( value ) )
		{
			return Array.Empty<Arg>();
		}

		return value.Split( ',', StringSplitOptions.RemoveEmptyEntries )
			.Select( x => Parse( x.Trim() ) )
			.ToArray();
	}

	public virtual string WrapFunctionCall( string functionCall, Side side )
	{
		return functionCall;
	}

	/// <summary>
	/// True when <see cref="WrapFunctionCall"/> wraps the managed call in real code (string
	/// marshalling, try/finally). Wrappers with a fat body like that aren't worth force-inlining.
	/// </summary>
	public virtual bool WrapsManagedCall => false;

	/// <summary>
	/// Apply the parsed argument role and modifiers after resolving its element type.
	/// </summary>
	internal Arg Wrap( Arg arg )
	{
		arg.Role = Role;
		if ( IsArray )
			return new ArgArray( arg ) { Role = Role };

		return arg.Flags == null ? arg : new ArgFlagsWrapper( arg ) { Role = Role };
	}
}

/// <summary>
/// Identifies the declaration that owns a type, independent of its variable name.
/// </summary>
internal enum ArgRole
{
	Parameter,
	Return,
	Field
}

/// <summary>
/// An ABI scalar whose only conversion is a different type spelling in C++.
/// </summary>
internal sealed class ArgScalar( string managed, string native = null ) : Arg
{
	/// <inheritdoc/>
	public override string ManagedType => managed;

	/// <inheritdoc/>
	public override string NativeType => native ?? managed;
}
