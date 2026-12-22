using Sandbox;
using System;
using System.Linq;

namespace Editor.ShaderGraph;

/// <summary>A Slang builtin with one to three numeric operands. A fixed operand width casts inputs before evaluation.
/// With a dynamic width, scalar reductions use the first operand's dimension and vector operations use the widest input.</summary>
public sealed record ShaderIntrinsic( string Operation, ShaderInput[] Inputs, int OperandWidth = 0, bool ScalarResult = false, string Module = null ) : ShaderOperation
{
	internal bool Infix { get; init; }
	internal bool WidthFromPair { get; init; }

	internal override NodeDefinition Define( string name, DisplayInfo display )
	{
		if ( Inputs is not { Length: >= 1 and <= 3 } || OperandWidth is < 0 or > 4 ||
			Inputs.Any( p => p?.NumericDefault == null ) )
			throw new ArgumentException( $"{name} requires one to three numeric inputs with valid component widths." );

		return new( name, InputNames( Inputs ), [Output], Emit, Parameters: Inputs,
			InputWidth: OperandWidth, ResultWidth: ScalarResult ? 1 : OperandWidth,
			Category: display.Group ?? "Math", Title: display.Name, Aliases: display.Alias )
			{ Operation = this, WidthRule = WidthFromPair ? WidthRule.FirstPair : WidthRule.Widest };
	}

	private SurfaceCompiler.Value Emit( SurfaceCompiler compiler, GraphNode node, string _ )
	{
		if ( Module != null ) compiler.Import( Module );
		var a = compiler.Operand( node, Inputs[0] );
		if ( Inputs.Length == 1 )
		{
			var width = OperandWidth == 0 ? a.Width : OperandWidth;
			return new( $"{Operation}( {a.As( width )} )", ScalarResult ? 1 : width );
		}

		var b = compiler.Operand( node, Inputs[1] );
		var size = OperandWidth != 0 ? OperandWidth : ScalarResult ? a.Width : Math.Max( a.Width, b.Width );
		if ( Inputs.Length == 3 )
		{
			var c = compiler.Operand( node, Inputs[2] );
			if ( OperandWidth == 0 && !ScalarResult && !WidthFromPair ) size = Math.Max( size, c.Width );
			return new( $"{Operation}( {a.As( size )}, {b.As( size )}, {c.As( size )} )", ScalarResult ? 1 : size );
		}

		if ( Infix )
		{
			// Slang broadcasts scalars on either side of an operator. Mixed vector
			// widths still need the graph's explicit padding.
			var left = a.Width == 1 ? a.Code : a.As( size );
			var right = b.Width == 1 ? b.Code : b.As( size );
			return new( $"{left} {Operation} {right}", size );
		}

		return new( $"{Operation}( {a.As( size )}, {b.As( size )} )", ScalarResult ? 1 : size );
	}
}
