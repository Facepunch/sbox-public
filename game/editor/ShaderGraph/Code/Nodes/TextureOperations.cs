using Sandbox;
using System;
using System.Linq;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	internal static NodeDefinition[] TextureOperations( string kind, string title, string sizeTitle )
	{
		var texture = new ShaderInput( "Texture", 0, "" )
		{
			TextureKind = kind,
			IsRequired = true,
			Description = $"Connect the Texture output of a {title} node."
		};
		var array = kind == "Texture2DArray";
		var volume = kind == "Texture3D";
		var mip = new ShaderInput( "MipLevel", 1 )
		{
			Label = "Mip Level",
			IsIndex = true,
			MaxIndex = volume ? 11 : 15,
			Description = "Zero selects the full resolution. Higher levels halve each dimension down to the smallest available mip."
		};
		var coords = kind switch
		{
			"TextureCube" => new ShaderInput( "Coords", 3, "" ) { Description = "3D lookup direction. Defaults to the view direction." },
			"Texture3D" => new ShaderInput( "Coords", 3, "" ) { Description = "Normalized XYZ coordinates. Defaults to the middle slice." },
			_ => ShaderInput.Uv()
		};
		ShaderInput[] inputs = array ? [texture, coords, ArraySlice, mip] : [texture, coords, mip];
		var ports = inputs.Select( input => input.Name ).ToArray();
		var lod = new NodeDefinition( kind + "LOD", ports, ["Result", "R", "G", "B", "A"],
			( c, n, _ ) => c.SampleLevel( n, texture, mip ), Category: "Texture", Title: title + " LOD",
			Parameters: inputs, InputWidths: inputs.Select( input => input.Width ).ToArray(), OutputWidths: [4, 1, 1, 1, 1] )
		{
			// Bind the resource directly without evaluating its original sampler or coordinates.
			Choices = volume ? VolumeChoices : SamplerChoices,
			ComponentSource = "Result",
			Reads = _ => new( ports.AsMemory( 1 ) ),
			Description = "Sample a specific mip level without screen derivatives.",
			Aliases = ["Sample Level", "Mip Level"]
		};

		// Query level zero once. Shifting its dimensions also works for non-power-of-two
		// textures and avoids asking the driver for a mip that doesn't exist.
		(string, int, NumberKind)[] dimensions = [
			("Width", 1, NumberKind.Int), ("Height", 1, NumberKind.Int),
			("TexelWidth", 1, NumberKind.Float), ("TexelHeight", 1, NumberKind.Float), ("Levels", 1, NumberKind.Int)
		];
		var layers = kind switch
		{
			"Texture2DArray" => "\nElements = int( layers );",
			"Texture3D" => "\nDepth = int( max( layers >> mip, 1u ) );",
			_ => ""
		};
		var size = new ShaderFunction( 0, [texture, mip], $$"""
			uint w, h, levels{{(array || volume ? ", layers" : "")}};
			Texture.GetDimensions( 0, w, h, {{(array || volume ? "layers, " : "")}}levels );
			uint mip = uint( clamp( MipLevel, 0.0, float( levels - 1u ) ) );
			Width = int( max( w >> mip, 1u ) );
			Height = int( max( h >> mip, 1u ) );
			TexelWidth = 1.0 / Width;
			TexelHeight = 1.0 / Height;
			Levels = int( levels );{{layers}}
			""" )
		{
			OutParameters = array || volume ? [.. dimensions, (array ? "Elements" : "Depth", 1, NumberKind.Int)] : dimensions
		};
		return [lod, size.Define( kind + "Size", new DisplayInfo { Name = sizeTitle + " Size", Group = "Texture" } ) with
		{
			Aliases = ["Get Dimensions", "Texel Size", "Mip Count"],
			Description = "Read dimensions in pixels, texel size in UV units and the number of mip levels without sampling.",
			PortLabels = new() { [("TexelWidth", true)] = "Texel Width", [("TexelHeight", true)] = "Texel Height", [("Levels", true)] = "Number of Levels" }
		}];
	}

	private Value SampleLevel( GraphNode node, ShaderInput input, ShaderInput mip )
	{
		var texture = TextureArgument( node, input, this );
		var sampler = surface.TextureSampler( node );
		var coords = ConnectedInput( node, "Coords" );
		var uv = input.TextureKind switch
		{
			"TextureCube" => coords?.As( 3 ) ?? CubeDirection(),
			"Texture3D" => sampler.Coordinates( coords?.As( 3 ) ?? "float3( i.Uv, 0.5 )" ),
			_ => sampler.Coordinates( coords?.As( 2 ) ?? "i.Uv" )
		};
		if ( input.TextureKind == "Texture2DArray" )
			uv = $"float3( {uv}, {Operand( node, ArraySlice ).As( 1 )} )";
		var level = Operand( node, mip ).As( 1 );
		surface.imageSamples++;
		// SampleLevel clamps the upper bound to the texture's available mip chain.
		var sample = $"{texture.Resource}.SampleLevel( {sampler}, {uv}, floor( max( {level}, 0.0 ) ) )";
		return new( ProcessPreviewSample( texture.Processor, sample ), 4 );
	}
}
