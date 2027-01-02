using System.Runtime.InteropServices;

namespace Borealis.Vulkan;

/// <summary>
/// KosmicKrisp computes a vertex's position differently in the depth prepass and the forward pass unless it's marked
/// Invariant, so foliage in wind fails the equal depth test. Marked as shaders load, so published packages get it too.
/// </summary>
internal static class SpirvInvariance
{
	const uint OpDecorate = 71, OpMemberDecorate = 72, BuiltIn = 11, Position = 0, Invariant = 18;

	internal static ReadOnlySpan<byte> MarkPositions( ReadOnlySpan<byte> spirv )
	{
		var words = MemoryMarshal.Cast<byte, uint>( spirv );
		var marks = new List<uint>();
		var insertAt = 0;

		for ( int at = 5, length; at < words.Length; at += length )
		{
			length = (int)(words[at] >> 16);
			if ( length == 0 || at + length > words.Length ) return spirv;

			if ( words.Slice( at, length ) is [var first, .. var target, BuiltIn, Position] && (first & 0xFFFF) is OpDecorate or OpMemberDecorate )
			{
				if ( marks.Count == 0 ) insertAt = at;
				marks.Add( (uint)(target.Length + 2) << 16 | first & 0xFFFF );
				marks.AddRange( target );
				marks.Add( Invariant );
			}
		}

		if ( marks.Count == 0 ) return spirv;

		var split = insertAt * sizeof( uint );
		return (byte[])[.. spirv[..split], .. MemoryMarshal.AsBytes( CollectionsMarshal.AsSpan( marks ) ), .. spirv[split..]];
	}
}
