using System;

namespace Editor.ShaderGraph;

public enum SwitchMode { Dynamic, Static }

public enum BranchComparison { Equal, NotEqual, GreaterThan, LessThan, GreaterThanOrEqual, LessThanOrEqual }

internal sealed partial class SurfaceCompiler
{
	private static readonly string[] Operators = ["==", "!=", ">", "<", ">=", "<="];
	private static readonly ShaderChoice Comparison = new ShaderChoice<BranchComparison>( "Operator" )
		{ Description = "Choose how to compare A and B. Equal and Not Equal test the exact values." };
	internal static readonly ShaderChoice Switch = new ShaderChoice<SwitchMode>( "SwitchMode" )
	{
		Preview = ChoicePreview.ImportOnly,
		Description = "Static lets Borealis specialize pixel shaders per material. Each combination can require another pipeline. Render attributes and previews always use Dynamic."
	};
	private static readonly ShaderToggle Enabled = new( "Enabled", false )
		{ Description = "Choose True by default when the material switch is enabled." };

	private static readonly ShaderInput CompareA = new( "A", 1 );
	private static readonly ShaderInput CompareB = new( "B", 1 );
	private static readonly ShaderInput Condition = new( "Condition", 1 )
		{ Description = "Choose False for zero and True for any other value." };

	internal static readonly NodeDefinition CompareNode = new( "Compare", ["A", "B"], ["Result"],
		(c, n, _) => new( $"({c.Compare( n )} ? 1.0 : 0.0)" ), Category: "Logic", InputWidth: 1, ResultWidth: 1,
		Parameters: [CompareA, CompareB], Aliases: ["Comparison", "Equal", "Greater Than", "Less Than"] )
		{ IsPure = true, Choices = [Comparison], Description = "Return 1 when the comparison is true and 0 otherwise. Use the result as a mask." };

	internal static readonly NodeDefinition ComparisonBranch = new( "Branch", ["True", "False", "A", "B"], ["Result"],
		(c, n, _) => c.Branch( n ), Category: "Logic", InputWidths: [0, 0, 1, 1], Parameters: [CompareA, CompareB] )
		{ WidthRule = WidthRule.FirstPair, Choices = [Comparison], Description = "Compare A and B to choose the True or False value. Name the switch to control it from a material." };

	// A named material switch never reads the comparison inputs, even if an imported graph retains old wires.
	internal static readonly NodeDefinition ParameterBranch = new( "Branch", ["True", "False"], ["Result"],
		(c, n, _) => c.Branch( n ), Category: "Logic", Toggle: Enabled )
		{ Choices = [Switch], Description = "Choose between True and False with a named material switch." };

	internal static readonly NodeDefinition BooleanNode = new( "Boolean", [], ["Result"],
		(c, n, _) => c.BooleanValue( n ), ResultWidth: 1, Category: "Logic", Toggle: Enabled, Aliases: ["Bool", "True", "False"] )
		{ Choices = [Switch], Description = "A true or false value. Give it a name to expose a material checkbox." };

	internal static readonly NodeDefinition SelectNode = new( "Select", ["True", "False", "Condition"], ["Result"],
		(c, n, _) => c.Choose( n, $"({c.Operand( n, Condition ).As( 1 )} != 0)" ), Category: "Logic", InputWidths: [0, 0, 1],
		Parameters: [Condition] )
		{ WidthRule = WidthRule.FirstPair, Description = "Choose True or False using a Boolean or a scalar mask. Zero means false." };

	private Value BooleanValue( GraphNode node ) => new( $"({SwitchCondition( node )} ? 1.0 : 0.0)" );

	private string SwitchCondition( GraphNode node )
	{
		var value = ToggleCondition( node, Enabled );
		return !preview && arguments == null && !graph.IsSubgraph && !string.IsNullOrWhiteSpace( node.ParameterName )
			? MaterialParameter( node, node.ParameterName, 1, value, boolean: true ) : value;
	}

	private string Compare( GraphNode node )
	{
		var a = Operand( node, CompareA ).As( 1 );
		var b = Operand( node, CompareB ).As( 1 );
		return SelectChoice( node, Comparison, index => $"{a} {Operators[index]} {b}" );
	}

	private Value Branch( GraphNode node, GraphNode parameter = null )
	{
		parameter ??= node;
		return Choose( node, string.IsNullOrWhiteSpace( parameter.ParameterName ) ? Compare( node ) : SwitchCondition( parameter ) );
	}

	private Value Choose( GraphNode node, string condition )
	{
		var yes = Input( node, "True" );
		var no = Input( node, "False" );
		var width = Math.Max( yes.Width, no.Width );
		return new( $"({condition} ? {yes.As( width )} : {no.As( width )})", width );
	}
}
