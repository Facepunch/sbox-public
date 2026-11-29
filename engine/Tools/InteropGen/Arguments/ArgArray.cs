namespace Facepunch.InteropGen;

/// <summary>
/// Wraps an element arg as an array ("type[]"), turning its types into pointers.
/// </summary>
public class ArgArray : ArgWrapper
{
	public ArgArray( Arg val )
	{
		Base = val;
		Name = Base.Name;
	}

	public override string NativeType => $"{Base.NativeType}*";
	public override string ManagedType => $"{Base.ManagedType}*";
	public override string ManagedDelegateType => $"{Base.ManagedType}*";
	public override string NativeDelegateType => NativeType;

	// Unlike ArgWrapper (which forwards to Base), an array's delegate type keeps the pointer.
	public override string DelegateType( Side side, Dir dir )
	{
		return side == Side.Managed ? ManagedDelegateType : NativeDelegateType;
	}
}

/// <summary>
/// A managed span pinned for the duration of a native call.
/// </summary>
internal sealed class ArgSpanInput( string elementType, string nativeConversion = null ) : Arg
{
	/// <inheritdoc/>
	public override string NativeType => "InteropBytes";
	/// <inheritdoc/>
	public override string ManagedType => $"ReadOnlySpan<{elementType}>";
	/// <inheritdoc/>
	public override string ManagedDelegateType => "global::Sandbox.InteropData";
	/// <inheritdoc/>
	public override bool WrapsManagedCall => true;

	/// <inheritdoc/>
	public override string ToInterop( Side side, string code = null )
	{
		return side == Side.Managed
			? $"new global::Sandbox.InteropData( _pin_{Name}, _bytes_{Name}.Length )"
			: base.ToInterop( side, code );
	}

	/// <inheritdoc/>
	public override string FromInterop( Side side, string code = null )
	{
		return side == Side.Native && nativeConversion != null ? $"{nativeConversion}( {code ?? Name} )" : base.FromInterop( side, code );
	}

	/// <inheritdoc/>
	public override string WrapFunctionCall( string functionCall, Side side )
	{
		return side == Side.Managed
			? $"var _bytes_{Name} = MemoryMarshal.AsBytes( {Name} ); fixed ( byte* _pin_{Name} = &MemoryMarshal.GetReference( _bytes_{Name} ) ) {{ {functionCall} }}"
			: base.WrapFunctionCall( functionCall, side );
	}
}

/// <summary>
/// A native array snapshot. The generated caller copies and releases it before returning the array.
/// </summary>
internal sealed class ArgArrayReturn( Arg element ) : Arg
{
	/// <inheritdoc/>
	public override string NativeType => "InteropBytes";
	/// <inheritdoc/>
	public override string ManagedType => $"{element.ManagedType}[]";
	/// <inheritdoc/>
	public override string ManagedDelegateType => "global::Sandbox.InteropData";
	/// <inheritdoc/>
	public override string DefaultValue => "{}";

	/// <inheritdoc/>
	public override string FromInterop( Side side, string code = null )
	{
		return side == Side.Managed ? $"{code}.TakeArray<{element.ManagedType}>()" : base.FromInterop( side, code );
	}
}

/// <summary>
/// A native output snapshot decoded and released by the managed caller, even if another output fails.
/// </summary>
internal sealed class ArgSnapshotOutput( Arg result ) : Arg
{
	/// <inheritdoc/>
	public override string ManagedType => $"out {result.ManagedType}";

	/// <inheritdoc/>
	public override string ManagedDelegateType => $"out {result.DelegateType( Side.Managed, Dir.Incoming )}";

	/// <inheritdoc/>
	public override string NativeType => $"{result.DelegateType( Side.Native, Dir.Outgoing )}*";

	/// <inheritdoc/>
	public override bool WrapsManagedCall => true;

	/// <inheritdoc/>
	public override string ToInterop( Side side, string code = null ) => side == Side.Managed ? $"out _out_{Name}" : base.ToInterop( side, code );

	/// <inheritdoc/>
	public override string WrapFunctionCall( string functionCall, Side side )
	{
		if ( side == Side.Native )
			return functionCall;

		string take = result.FromInterop( Side.Managed, $"_out_{Name}" );
		return $"global::Sandbox.InteropData _out_{Name} = default; try {{ {functionCall} }} finally {{ {Name} = {take}; }}";
	}
}
