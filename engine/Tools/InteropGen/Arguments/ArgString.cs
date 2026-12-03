namespace Facepunch.InteropGen;

/// <summary>
/// Marshals UTF-8 strings, including native results returned as InteropString.
/// </summary>
public class ArgString : Arg
{
	internal bool IsNativeReturn { get; set; }
	private bool IsCallbackReturn => IsReturn && !IsNativeReturn;

	/// <inheritdoc/>
	internal override bool ConvertsInlineReturn => !IsNativeReturn || HasFlag( "stable" );

	/// <inheritdoc/>
	public override string DefaultValue => IsNativeReturn ? "{}" : base.DefaultValue;
	/// <inheritdoc/>
	public override string ManagedType => "string";
	/// <inheritdoc/>
	public override string ManagedDelegateType => "IntPtr";
	/// <inheritdoc/>
	public override string NativeType => IsCallbackReturn ? "CUtlString" : "const char*";
	/// <inheritdoc/>
	public override bool WrapsManagedCall => true;

	/// <inheritdoc/>
	public override string DelegateType( Side side, Dir dir )
	{
		if ( IsCallbackReturn )
			return side == Side.Native ? "InteropString" : "global::Sandbox.InteropData";

		// A field shares one Arg between its getter and setter. Only its getter returns InteropString.
		return (IsNativeReturn, side, dir) switch
		{
			(true, Side.Native, Dir.Outgoing ) => "InteropString",
			(true, Side.Managed, Dir.Incoming ) => "global::Sandbox.InteropData",
			_ => base.DelegateType( side, dir )
		};
	}

	/// <inheritdoc/>
	public override string ReturnWrapCall( string call, Side side )
	{
		if ( side != Side.Native )
		{
			return base.ReturnWrapCall( call, side );
		}

		if ( IsCallbackReturn )
			return $"return ({call}).TakeCallbackResult();";

		return HasFlag( "stable" )
			? $"return InteropString::BorrowString( {call} );"
			: base.ReturnWrapCall( call, side );
	}

	/// <inheritdoc/>
	public override string ToInterop( Side side, string code = null )
	{
		code ??= Name;

		return side == Side.Managed
			? IsCallbackReturn ? $"global::Sandbox.InteropData.FromCallbackString( {code} )" : $"_str_{code}.Pointer"
			: base.ToInterop( side, code );
	}

	/// <inheritdoc/>
	public override string FromInterop( Side side, string code = null )
	{
		code ??= Name;

		if ( side == Side.Native )
			return base.FromInterop( side, code );

		return IsNativeReturn ? $"{code}.TakeString()" : $"{StringTools}.GetString( {code} )";
	}

	/// <inheritdoc/>
	public override string WrapFunctionCall( string functionCall, Side side )
	{
		if ( side == Side.Managed )
		{
			return $"var _str_{Name} = new {StringTools}.InteropString( {Name}, stackalloc byte[256] ); try {{ {functionCall} }} finally {{ _str_{Name}.Free(); }} ";
		}

		return base.WrapFunctionCall( functionCall, side );
	}
}
