namespace Editor.ShaderGraph;

public enum DerivativePrecision { Standard, Coarse, Fine }
public enum ExponentBase { BaseE, Base2 }
public enum LogBase { BaseE, Base2, Base10 }

[Sandbox.SkipHotload]
internal static class UnaryFunctions
{
	internal static readonly ShaderChoice Precision = new ShaderChoice<DerivativePrecision>( "Precision", v => v == "Course" ? "Coarse" : v )
		{ Description = "Choose how neighboring pixels are sampled. Fine tracks local variation more closely than Coarse." };
	internal static readonly ShaderChoice Exponent = new ShaderChoice<ExponentBase>( "Base" )
		{ Description = "Choose the number to raise to the input power." };
	internal static readonly ShaderChoice Logarithm = new ShaderChoice<LogBase>( "Base" )
		{ Description = "Choose e, 2 or 10 as the base of the logarithm." };

	internal static NodeDefinition Define( string name, string alias, string description, bool derivative, ShaderChoice choice, params string[] functions ) =>
		new NodeDefinition( name, ["Input"], ["Result"], (c, n, _) => c.UnaryFunction( n, functions, choice ),
			Title: name, Aliases: [alias] )
		{ Description = description, UnaryOperations = functions, UsesScreenDerivatives = derivative, Choices = choice == null ? [] : [choice] };
}

internal sealed partial class SurfaceCompiler
{
	internal Value UnaryFunction( GraphNode node, string[] functions, ShaderChoice choice )
	{
		var input = Input( node, "Input" );
		string Call( int index ) => $"{functions[index]}( {input.Code} )";
		return new( choice == null ? Call( 0 ) : SelectChoice( node, choice, Call ), input.Width );
	}
}
