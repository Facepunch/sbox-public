namespace Facepunch.InteropGen;

public class ArgQIcon : ArgString
{
	public override string FromInterop( Side side, string code = null )
	{
		code ??= Name;

		return side == Side.Native ? $"FindOrCreateQIcon( {code} )" : base.FromInterop( side, code );
	}
}

public class ArgQPointF : Arg
{
	/// <inheritdoc/>
	internal override bool ConvertsInlineReturn => true;

	public override string ManagedType => "Vector3";
	public override string NativeType => "Vector";

	public override string ReturnWrapCall( string call, Side side )
	{
		if ( side == Side.Native )
		{
			string str = $"auto __r = {call};\n";
			str += $"\t\treturn Vector( __r.x(), __r.y(), 0 );";

			return str;
		}

		return base.ReturnWrapCall( call, side );
	}

	public override string FromInterop( Side side, string code = null )
	{
		code ??= Name;

		return side == Side.Native ? $"QPointF( {code}.x, {code}.y )" : base.FromInterop( side, code );
	}
}

public class ArgQPoint : ArgQPointF
{

	public override string FromInterop( Side side, string code = null )
	{
		code ??= Name;

		return side == Side.Native ? $"QPoint( {code}.x, {code}.y )" : base.FromInterop( side, code );
	}
}

public class ArgQSize : ArgQPointF
{
	public override string ReturnWrapCall( string call, Side side )
	{
		if ( side == Side.Native )
		{
			string str = $"auto __r = {call};\n";
			str += $"\t\treturn Vector( __r.width(), __r.height(), 0 );";

			return str;
		}

		return base.ReturnWrapCall( call, side );
	}

	public override string FromInterop( Side side, string code = null )
	{
		code ??= Name;

		return side == Side.Native ? $"QSize( {code}.x, {code}.y )" : base.FromInterop( side, code );
	}
}

public class ArgQSizeF : ArgQSize
{
	public override string FromInterop( Side side, string code = null )
	{
		code ??= Name;

		return side == Side.Native ? $"QSizeF( {code}.x, {code}.y )" : base.FromInterop( side, code );
	}
}

public class ArgQColor : Arg
{
	/// <inheritdoc/>
	internal override bool ConvertsInlineReturn => true;

	public override string ManagedType => "Color32";
	public override string NativeType => "Color";

	public override string ReturnWrapCall( string call, Side side )
	{
		if ( side == Side.Native )
		{
			string str = $"auto __r = {call};\n";
			str += $"\t\treturn Color( __r.red(), __r.green(), __r.blue(), __r.alpha() );";

			return str;
		}

		return base.ReturnWrapCall( call, side );
	}

	public override string FromInterop( Side side, string code = null )
	{
		code ??= Name;

		return side == Side.Native ? $"QColor::fromRgb( {code}.r(), {code}.g(), {code}.b(), {code}.a() )" : base.FromInterop( side, code );
	}
}

public class ArgQRectf : Arg
{
	public override string ManagedType => "QRectF";
	public override string NativeType => "QRectF";
}

public class ArgQString : Arg
{
	public override string ManagedType => "string";
	public override string ManagedDelegateType => "IntPtr";
	public override string NativeType => "QString";
	public override string NativeDelegateType => "const QChar *";
	public override bool WrapsManagedCall => true;

	public override string ToInterop( Side side, string code = null )
	{
		code ??= Name;

		return side == Side.Managed ? $"(IntPtr)_str_{code}" : $"{code}.unicode()";
	}

	public override string FromInterop( Side side, string code = null )
	{
		code ??= Name;

		return side == Side.Managed ? $"{StringTools}.GetWString( {code} )" : $"QString( {code} )";
	}

	public override string WrapFunctionCall( string functionCall, Side side )
	{
		if ( side == Side.Managed )
		{
			return $"fixed( char* _str_{Name} = {Name} ) {{ {functionCall} }} ";
		}

		return base.WrapFunctionCall( functionCall, side );
	}
}
