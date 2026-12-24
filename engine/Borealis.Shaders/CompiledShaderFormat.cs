namespace Borealis.Shaders;

/// <summary>Identifies compiled shader containers without loading a compiler or reading their payload.</summary>
public static class CompiledShaderFormat
{
	/// <summary>Whether the file starts with the Slang container signature, with or without a runtime projection.</summary>
	public static bool IsSlang( ReadOnlySpan<byte> start ) => start.StartsWith( "SLGC"u8 );
}
