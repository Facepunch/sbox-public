using System.Linq;

namespace Editor.ShaderGraph;

/// <summary>Preserve legacy socket identifiers while presenting descriptive range endpoints.</summary>
[Sandbox.SkipHotload]
internal static class MapRange
{
	private static readonly ShaderInput[] Inputs =
	[
		new( "A", 1, "0.5", "In" ) { Label = "Value" },
		new( "B", 1, "0", "InMin" ) { Label = "From Min" },
		new( "C", 1, "1", "InMax" ) { Label = "From Max" },
		new( "D", 1, "0", "OutMin" ) { Label = "To Min" },
		new( "E", 1, "1", "OutMax" ) { Label = "To Max" }
	];
	private static readonly ShaderToggle Clamp = new( "Clamp", true )
		{ Description = "Keep the result between the two destination values." };
	internal static readonly NodeDefinition Definition = new( "RemapValue", Inputs.Select( i => i.Name ).ToArray(), ["Result"],
		Emit, Parameters: Inputs, Title: "Map Range", Aliases: ["Remap"], Toggle: Clamp )
		{ Description = "Map a value from one range to another. Enable Clamp to keep it within the destination range." };

	private static SurfaceCompiler.Value Emit( SurfaceCompiler compiler, GraphNode node, string output )
	{
		var values = Inputs.Select( input => compiler.Operand( node, input ) ).ToArray();
		var width = values.Max( v => v.Width );
		string At( int index ) => values[index].As( width );
		var lower = At( 1 );
		var upper = At( 2 );
		// Artists use coincident limits as a threshold. Preserve the clamped result
		// per channel without relying on the GPU's handling of infinity or NaN.
		var value = At( 0 );
		var fraction = $"(({value} - {lower}) / ({upper} - {lower}))";
		var clamped = $"select( {upper} == {lower}, select( {value} > {lower}, 1.0, 0.0 ), saturate( {fraction} ) )";
		var t = compiler.Select( node, Clamp, clamped, $"select( {upper} == {lower}, 0.0, {fraction} )" );
		return new( $"lerp( {At( 3 )}, {At( 4 )}, {t} )", width );
	}
}
