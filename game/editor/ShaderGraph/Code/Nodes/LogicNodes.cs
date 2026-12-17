namespace Editor.ShaderGraph;

/// <summary>Logical operations accept scalar masks. Zero is false and every nonzero value is true.</summary>
public static class LogicNodes
{
	/// <summary>Return 1 when both inputs are nonzero.</summary>
	[ShaderNode( IsPure = true ), Title( "AND" ), Category( "Logic" ), Alias( "Boolean And" )]
	public static ShaderFunction And() => Binary( "a && b" );

	/// <summary>Return 1 when either input or both are nonzero.</summary>
	[ShaderNode( IsPure = true ), Title( "OR" ), Category( "Logic" ), Alias( "Boolean Or" )]
	public static ShaderFunction Or() => Binary( "a || b" );

	/// <summary>Return 1 when exactly one input is nonzero.</summary>
	[ShaderNode( IsPure = true ), Title( "XOR" ), Category( "Logic" ), Alias( "Exclusive Or", "Boolean Xor" )]
	public static ShaderFunction Xor() => Binary( "a != b" );

	/// <summary>Return 1 when at least one input is zero.</summary>
	[ShaderNode( IsPure = true ), Title( "NAND" ), Category( "Logic" ), Alias( "Boolean Nand" )]
	public static ShaderFunction Nand() => Binary( "!(a && b)" );

	/// <summary>Return 1 when both inputs are zero.</summary>
	[ShaderNode( IsPure = true ), Title( "NOR" ), Category( "Logic" ), Alias( "Boolean Nor" )]
	public static ShaderFunction Nor() => Binary( "!(a || b)" );

	/// <summary>Return 1 when both inputs have the same truth value.</summary>
	[ShaderNode( IsPure = true ), Title( "XNOR" ), Category( "Logic" ), Alias( "Equivalent", "Boolean Equal" )]
	public static ShaderFunction Xnor() => Binary( "a == b" );

	/// <summary>Return 1 if A is zero or B is nonzero. Use this when A requires B.</summary>
	[ShaderNode( IsPure = true ), Category( "Logic" ), Alias( "Implies" )]
	public static ShaderFunction Implication() => Binary( "!a || b" );

	/// <summary>Keep mask A only where B is zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Logic" ), Alias( "And Not", "Not Implies" )]
	public static ShaderFunction NotImplication() => Binary( "a && !b" );

	/// <summary>Return 1 for zero and 0 for any nonzero input.</summary>
	[ShaderNode( IsPure = true ), Title( "NOT" ), Category( "Logic" ), Alias( "Boolean Not" )]
	public static ShaderFunction Not() => new( 1, [new( "Input", 1 )], "return Input == 0.0 ? 1.0 : 0.0;" );

	private static ShaderFunction Binary( string condition ) => new( 1, [new( "A", 1 ), new( "B", 1 )],
		$$"""
		bool a = A != 0.0;
		bool b = B != 0.0;
		return {{condition}} ? 1.0 : 0.0;
		""" );
}
