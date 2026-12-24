using System.IO;
using Borealis.Slang;

namespace Borealis.ShaderRuntime;

/// <summary>Surface and raw records in the runtime archive's shared SPIR-V blob table.</summary>
internal static class SurfaceShaderBinary
{
	internal static void Write( BinaryWriter writer, CompiledShader shader, Func<byte[], int> blob )
	{
		Validate( shader );
		ShaderBinary.WriteShader( writer, shader, blob );
	}

	internal static CompiledShader Read( BinaryReader reader, byte[][] blobs, string path )
	{
		var shader = ShaderBinary.ReadShader( reader, path?.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) == true ? path[..^2] : path, path is null ? [] : [path], true, blobs: blobs );
		Validate( shader );
		return shader;
	}

	internal static void Validate( CompiledShader shader )
	{
		if ( shader is null || string.IsNullOrEmpty( shader.Name ) || !Enum.IsDefined( shader.Tier ) || shader.Passes is null ) throw new InvalidDataException( "Invalid surface shader." );
		foreach ( var pass in shader.Passes.Values )
		{
			if ( pass is null || string.IsNullOrEmpty( pass.Name ) || pass.Vertex is null ) throw new InvalidDataException( "Invalid surface pass." );
			foreach ( var stage in new[] { pass.Vertex, pass.Pixel } )
			{
				if ( stage is null ) continue;
				if ( stage.Spirv is not { Length: >= 20 } spirv || spirv.Length % 4 != 0 || System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian( spirv ) != 0x07230203 ) throw new InvalidDataException( "Invalid surface SPIR-V." );
				if ( !Enum.IsDefined( stage.Stage ) || string.IsNullOrEmpty( stage.Entry ) || stage.Bindings is null || stage.Inputs is null || stage.Specializations is null ) throw new InvalidDataException( "Invalid surface stage metadata." );
			}
		}
		if ( shader.Material is { } material )
		{
			if ( material.Size < 0 || material.Size > ShaderBinary.MaxPayloadBytes || material.Fields is null ) throw new InvalidDataException( "Invalid surface material layout." );
			foreach ( var field in material.Fields )
				if ( field is null || field.Offset < 0 || field.Components < 1 || (long)field.Offset + field.Size > material.Size ) throw new InvalidDataException( "Invalid surface material field." );
		}
	}
}
