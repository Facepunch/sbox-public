using System;
using System.Text;

namespace Editor.ShaderGraph;

public enum ColorBlendMode
{
	Mix, Darken, Multiply, ColorBurn, LinearBurn, Lighten, Screen, ColorDodge, LinearDodge, Overlay,
	SoftLight, HardLight, VividLight, LinearLight, HardMix, Difference, Exclusion, Subtract, Divide, Add
}

internal sealed partial class SurfaceCompiler
{
	private static readonly ShaderInput BlendA = new( "A", [0, 0, 0, 1] );
	private static readonly ShaderInput BlendB = new( "B", 4, "1" );
	private static readonly ShaderInput Fraction = new( "C", 1, "0.5", "Fraction" ) { Label = "Fraction" };
	private static readonly ShaderChoice BlendOperation = new ShaderChoice<ColorBlendMode>( "BlendMode" )
		{ Description = "Choose how the colors combine before Fraction is applied." };
	private static readonly ShaderToggle ClampBlend = new( "Clamp", true )
		{ Description = "Limit every channel of the blended result to the range 0 to 1." };
	internal static readonly NodeDefinition BlendNode = new( "Blend", ["A", "B", "C"], ["Result"],
		(c, n, _) => c.BlendColors( n ), Parameters: [BlendA, BlendB, Fraction], Category: "Color", Toggle: ClampBlend )
		{ WidthRule = WidthRule.FirstPair, Choices = [BlendOperation], Description = "Blend B over A with the selected operation. Fraction controls the strength of the effect." };

	private Value BlendColors( GraphNode node )
	{
		var first = Operand( node, BlendA );
		var second = Operand( node, BlendB );
		var width = Math.Max( first.Width, second.Width );
		var a = first.As( width );
		var b = second.As( width );
		var t = Operand( node, Fraction );
		var mode = (ColorBlendMode)BlendOperation.Read( node );
		var target = preview ? PreviewBlend( node, mode, a, b, width ) : BlendTarget( mode, a, b, width );
		var mixed = Local( new( $"lerp( {a}, {target}, {t.As( t.Width == 1 ? 1 : width )} )", width ) );
		return new( Select( node, ClampBlend, $"saturate( {mixed.Code} )", mixed.Code ), width );
	}

	// All layers of the same width share one preview function. The saved shader
	// inlines only the chosen operation, using the same equations as the preview.
	internal static readonly (string Name, string Source)[] BlendFunctions =
		Array.ConvertAll( new[] { 1, 2, 3, 4 }, BuildBlendFunction );

	private static (string, string) BuildBlendFunction( int width )
	{
		var type = FloatType( width );
		var name = $"sg_blend{width}";
		var cases = new StringBuilder();
		foreach ( var mode in Enum.GetValues<ColorBlendMode>() )
			cases.AppendLine( $"        case {(int)mode}: return {BlendTarget( mode, "a", "b", width )};" );
		cases.Append( "        default: return b;" );
		return (name, $$"""
			{{type}} {{name}}( {{type}} a, {{type}} b, int mode )
			{
			    switch ( mode )
			    {
			{{cases}}
			    }
			}
			""");
	}

	private string PreviewBlend( GraphNode node, ColorBlendMode mode, string a, string b, int width )
	{
		var (name, source) = BlendFunctions[width - 1];
		Declare( name, source );
		var field = BindPreview( node, BlendOperation.Name, [(int)mode] );
		return $"{name}( {a}, {b}, int( {field} ) )";
	}

	private static string BlendTarget( ColorBlendMode mode, string a, string b, int width )
	{
		// These arithmetic modes blend every channel, including alpha.
		switch ( mode )
		{
			case ColorBlendMode.Mix: return b;
			case ColorBlendMode.Darken: return $"min({a}, {b})";
			case ColorBlendMode.Lighten: return $"max({a}, {b})";
			case ColorBlendMode.Multiply: return $"{a} * {b}";
			case ColorBlendMode.Screen: return $"{a} + {b} - {a} * {b}";
			case ColorBlendMode.Difference: return $"abs({a} - {b})";
			case ColorBlendMode.Exclusion: return $"{a} + {b} - 2 * {a} * {b}";
			case ColorBlendMode.Subtract: return $"max(0, {a} - {b})";
			case ColorBlendMode.Add: return $"min(1, {a} + {b})";
		}

		// Legacy layer modes preserve the greater input alpha before applying the fraction.
		var alpha = width == 4 ? $"max({a}.a, {b}.a)" : null;
		if ( width == 4 ) { a += ".rgb"; b += ".rgb"; }
		string Burn( string weight ) => $"select({a} >= 1, 1, select({weight} <= 0, 0, 1 - saturate((1 - {a}) / {weight})))";
		string Dodge( string weight ) => $"select({a} <= 0, 0, select({weight} >= 1, 1, saturate({a} / (1 - {weight}))))";
		string Contrast( string pivot ) => $"select({pivot} <= 0.5, 2 * {a} * {b}, 1 - 2 * (1 - {a}) * (1 - {b}))";
		var color = mode switch
		{
			ColorBlendMode.ColorBurn => Burn( b ),
			ColorBlendMode.LinearBurn => $"max(0, {a} + {b} - 1)",
			ColorBlendMode.ColorDodge => Dodge( b ),
			ColorBlendMode.LinearDodge => $"min(1, {a} + {b})",
			ColorBlendMode.Overlay => Contrast( a ),
			ColorBlendMode.HardLight => Contrast( b ),
			ColorBlendMode.SoftLight => $"select({b} <= 0.5, 2 * {a} * {b} * (1 + {a}), sqrt({a}) * (2 * {b} - 1) + 2 * {a} * (1 - {b}))",
			ColorBlendMode.VividLight => $"select({b} <= 0.5, {Burn( $"(2 * {b})" )}, {Dodge( $"(2 * {b} - 1)" )})",
			ColorBlendMode.LinearLight => $"select({b} <= 0.5, max(0, {a} + 2 * {b} - 1), min(1, {a} + 2 * {b} - 1))",
			ColorBlendMode.HardMix => $"step(1, {a} + {b})",
			ColorBlendMode.Divide => $"select({b} > 0, saturate({a} / {b}), 0)",
			_ => throw new ArgumentOutOfRangeException( nameof( mode ) )
		};
		return alpha == null ? color : $"float4({color}, {alpha})";
	}
}
