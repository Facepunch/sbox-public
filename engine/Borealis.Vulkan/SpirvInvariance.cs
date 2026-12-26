using System.Runtime.InteropServices;

namespace Borealis.Vulkan;

/// <summary>
/// Marks a compiled vertex shader's position outputs Invariant, so separate pipelines compute matching positions. Works on
/// SPIR-V as it's loaded, so shaders in published packages get it without being compiled again.
/// </summary>
internal static class SpirvInvariance
{
	const int HeaderWords = 5;
	const uint OpEntryPoint = 15, OpDecorate = 71, OpMemberDecorate = 72;
	const uint VertexModel = 0;
	const uint BuiltInDecoration = 11, InvariantDecoration = 18;
	const uint PositionBuiltIn = 0;

	/// <summary>
	/// The shader with its position outputs marked. Null when there's nothing to mark: it has no vertex entry point, writes no
	/// position, marks outputs itself, or isn't well formed.
	/// </summary>
	internal static byte[] MarkPositions( ReadOnlySpan<byte> spirv )
	{
		var words = MemoryMarshal.Cast<byte, uint>( spirv );
		var isVertex = false;
		var firstDecoration = -1;
		var marks = new List<uint>();

		for ( int at = HeaderWords; at < words.Length; )
		{
			var length = (int)(words[at] >> 16);
			if ( length == 0 || at + length > words.Length ) return null;

			var instruction = words.Slice( at, length );
			var op = instruction[0] & 0xFFFF;

			if ( op == OpEntryPoint ) isVertex |= instruction is [_, VertexModel, ..];

			if ( op is OpDecorate or OpMemberDecorate )
			{
				if ( firstDecoration < 0 ) firstDecoration = at;

				// What's decorated (an id, or a struct and its member), then the decoration and its operands
				var decorationAt = op == OpDecorate ? 2 : 3;
				if ( length <= decorationAt ) return null;

				var target = instruction[1..decorationAt];
				var decoration = instruction[decorationAt..];
				if ( decoration[0] == InvariantDecoration ) return null;

				if ( decoration is [BuiltInDecoration, PositionBuiltIn] )
				{
					marks.Add( (uint)(target.Length + 2) << 16 | op );
					marks.AddRange( target );
					marks.Add( InvariantDecoration );
				}
			}

			at += length;
		}

		if ( !isVertex || marks.Count == 0 ) return null;

		// Decorations can be in any order, so the new ones go before the first
		return
		[
			.. MemoryMarshal.AsBytes( words[..firstDecoration] ),
			.. MemoryMarshal.AsBytes( CollectionsMarshal.AsSpan( marks ) ),
			.. MemoryMarshal.AsBytes( words[firstDecoration..] )
		];
	}
}
