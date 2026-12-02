using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// Zeroed bytes outside the managed heap, freed when this is collected. A mesh's buffers keep their geometry here, as
/// native kept a mesh made in code's: the garbage collector neither counts nor moves them. Keep this alive
/// (<see cref="GC.KeepAlive"/>) for as long as its <see cref="Span"/> is used.
/// </summary>
internal sealed unsafe class NativeBytes
{
	readonly byte* pointer;

	/// <summary>How many bytes there are.</summary>
	public int Length { get; }

	public NativeBytes( int length )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( length );
		pointer = (byte*)NativeMemory.AllocZeroed( (nuint)Math.Max( length, 1 ) );
		Length = length;
	}

	~NativeBytes() => NativeMemory.Free( pointer );

	/// <summary>The bytes; valid while this is alive.</summary>
	public Span<byte> Span => new( pointer, Length );

	/// <summary>A managed copy of the bytes.</summary>
	public byte[] ToArray()
	{
		var copy = Span.ToArray();
		GC.KeepAlive( this );
		return copy;
	}
}
