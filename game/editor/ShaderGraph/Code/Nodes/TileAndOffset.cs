namespace Editor.ShaderGraph;

[Sandbox.SkipHotload]
internal static class TileAndOffset
{
	private static readonly ShaderInput Tile = new( "Tile", 2, "1" );
	private static readonly ShaderInput Offset = new( "Offset", 2 );
	private static readonly ShaderToggle Wrap = new( "WrapTo01", false )
		{ Description = "Repeat the adjusted coordinates in the range from 0 to 1." };

	internal static readonly NodeDefinition Definition = new( "TileAndOffset", ["Coords", Tile.Name, Offset.Name], ["Result"],
		Emit, InputWidth: 2, ResultWidth: 2, Parameters: [Tile, Offset], Category: "Texture", Toggle: Wrap )
		{
			Description = "Scale UV coordinates by Tile, then shift them by Offset. Enable wrapping to repeat the pattern.",
			InputDescriptions = new() { ["Coords"] = ShaderInput.UvDescription }
		};

	private static SurfaceCompiler.Value Emit( SurfaceCompiler compiler, GraphNode node, string output )
	{
		var uv = compiler.ConnectedInput( node, "Coords" )?.As( 2 ) ?? "i.Uv";
		var tile = compiler.Operand( node, Tile ).As( 2 );
		var offset = compiler.Operand( node, Offset ).As( 2 );
		var coords = $"{uv} * {tile} + {offset}";
		return new( compiler.Select( node, Wrap, $"frac( {coords} )", coords ), 2 );
	}
}
