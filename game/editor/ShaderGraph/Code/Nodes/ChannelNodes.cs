using System;

namespace Editor.ShaderGraph;

public enum SwizzleChannel { Red, Green, Blue, Alpha }

// Each non-empty combination is both a saved option and an XYZW bit mask.
internal enum MaskChannels { X = 1, Y, XY, Z, XZ, YZ, XYZ, W, XW, YW, XYW, ZW, XZW, YZW, XYZW }

[Sandbox.SkipHotload]
internal static class ChannelNodes
{
	private static readonly string[] Channels = ["X", "Y", "Z", "W"];
	private static readonly ShaderInput[] Components = [new( "X", 1 ), new( "Y", 1 ), new( "Z", 1 ), new( "W", 1 )];

	internal static readonly NodeDefinition Split = new( "SplitVector", ["Input"], Channels, SplitChannel,
		ResultWidth: 1, Category: "Channel", Title: "Split Vector", Aliases: ["Separate XYZ", "Separate Color"] )
		{ ComponentInput = "Input", Description = "Separate a vector into individual components. Missing components return 0." };

	internal static readonly NodeDefinition Combine = new( "CombineVector", Channels, ["XYZW", "XYZ", "XY"], CombineChannels,
		InputWidth: 1, OutputWidths: [4, 3, 2], Parameters: Components, Category: "Channel", Title: "Combine Vector", Aliases: ["Combine XYZ", "Combine Color"] )
	{ Reads = output => new( Channels.AsMemory( 0, output.Length ) ), Description = "Build a vector from individual numbers. Choose XY, XYZ or XYZW to set its length." };

	internal static readonly NodeDefinition Append = new( "AppendVector", ["A", "B"], ["Output"], AppendChannels,
		Category: "Channel", Title: "Append Vector" )
		{ WidthRule = WidthRule.Append, Description = "Join the components of A followed by B, up to four components in total." };

	internal static readonly NodeDefinition Swizzle = new( "SwizzleVector", ["Input"], ["Output"], (c, n, _) => c.Swizzle( n ),
		ResultWidth: 4, Category: "Channel", Title: "Swizzle Vector" )
	{
		Description = "Reorder or repeat input components to build a four-component vector.",
		Choices = Array.ConvertAll( Enum.GetValues<SwizzleChannel>(), channel =>
			(ShaderChoice)new ShaderChoice<SwizzleChannel>( $"{channel}Out", defaultValue: channel )
			{ Description = $"Choose which input component to copy into {channel}." } )
	};

	internal static readonly ShaderChoice<MaskChannels> Mask = new( "Channels", defaultValue: MaskChannels.XY )
	{
		Preview = ChoicePreview.Declaration,
		Description = "Keep at least one channel. Selected channels are packed in XYZW order."
	};

	internal static readonly NodeDefinition ComponentMask = new( "ComponentMask", ["Input"], ["Result"], MaskComponents,
		ResultWidth: 2, Category: "Channel", Title: "Component Mask", Aliases: ["Channel Mask", "RGBA Mask"] )
	{
		Choices = [Mask],
		Description = "Keep selected components in order. XZW returns a float3 containing X, Z and W. Missing components return zero."
	};

	private static readonly NodeDefinition[] MaskWidths =
	[
		ComponentMask with { ResultWidth = 1 },
		ComponentMask,
		ComponentMask with { ResultWidth = 3 },
		ComponentMask with { ResultWidth = 4 }
	];

	internal static NodeDefinition DescribeMask( GraphNode node )
	{
		var index = node.SelectedIndex( Mask );
		return index < 0 ? ComponentMask : MaskWidths[Mask.Options[index].Length - 1];
	}

	internal static string ReadMask( GraphNode node ) => Mask.Options[Mask.Read( node )];

	private static SurfaceCompiler.Value MaskComponents( SurfaceCompiler compiler, GraphNode node, string output )
	{
		var input = compiler.Input( node, "Input" );
		var channels = ReadMask( node );
		if ( channels.Length == 1 ) return input.Component( "XYZW".IndexOf( channels[0] ) );

		var source = input.Width == 1 ? $"float4( {input.Code}, 0, 0, 0 )" : input.As( 4 );
		return new( $"{source}.{channels.ToLowerInvariant()}", channels.Length );
	}

	internal static string AppendError( int a, int b ) =>
		$"Append Vector has {a + b} components ({a} + {b}). Choose a smaller output or use Split Vector to keep at most four.";

	private static SurfaceCompiler.Value AppendChannels( SurfaceCompiler compiler, GraphNode node, string output )
	{
		var a = compiler.Input( node, "A" );
		var b = compiler.Input( node, "B" );
		var width = a.Width + b.Width;
		if ( width > 4 )
			throw GraphCompileException.At( node.Id, output, AppendError( a.Width, b.Width ) );
		return new( $"float{width}( {a.Code}, {b.Code} )", width );
	}

	private static SurfaceCompiler.Value SplitChannel( SurfaceCompiler compiler, GraphNode node, string output ) =>
		compiler.Input( node, "Input" ).Component( Array.IndexOf( Channels, output ) );

	private static SurfaceCompiler.Value CombineChannels( SurfaceCompiler compiler, GraphNode node, string output )
	{
		var components = new string[output.Length];
		for ( var i = 0; i < components.Length; i++ )
			components[i] = compiler.Operand( node, Components[i] ).As( 1 );
		return new( $"float{components.Length}( {string.Join( ", ", components )} )", components.Length );
	}
}

internal sealed partial class SurfaceCompiler
{
	internal Value Swizzle( GraphNode node )
	{
		var input = Input( node, "Input" ).As( 4 );
		var channels = ChannelNodes.Swizzle.Choices;
		if ( !preview )
		{
			Span<char> mask = stackalloc char[4];
			for ( int i = 0; i < channels.Length; i++ ) mask[i] = "xyzw"[channels[i].Read( node )];
			return new( $"{input}.{mask}", 4 );
		}

		// Preview selectors are uniforms, so changing a channel only updates its binding.
		var components = Array.ConvertAll( channels, channel =>
		{
			var index = BindPreview( node, channel.Name, [channel.Read( node )] );
			return $"{input}[int({index})]";
		} );
		return new( $"float4( {string.Join( ", ", components )} )", 4 );
	}
}
