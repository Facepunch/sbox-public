using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Sandbox.AssetCompiler.Resources;

/// <summary>
/// A block of structures as compiled files lay them out: pointers are offsets from where they're stored. Space is allocated
/// zeroed, then filled by position, so a structure can point at what's written after it.
/// </summary>
public sealed class ResourceStream
{
	byte[] data = new byte[256];

	public int Length { get; private set; }

	public ReadOnlySpan<byte> Bytes => data.AsSpan( 0, Length );

	public byte[] ToArray() => Bytes.ToArray();

	/// <summary>Zeroes up to the next multiple of <paramref name="alignment"/>.</summary>
	public void Align( int alignment ) => Allocate( (alignment - Length % alignment) % alignment );

	/// <summary>Zeroed space at the end, and where it is.</summary>
	public int Allocate( int size, int alignment = 1 )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( size );
		if ( alignment > 1 ) Align( alignment );
		var at = Length;
		var length = checked(at + size);
		if ( length > data.Length ) Array.Resize( ref data, (int)Math.Max( length, Math.Min( data.Length * 2L, Array.MaxLength ) ) );
		Length = length;
		return at;
	}

	public int Write( ReadOnlySpan<byte> bytes )
	{
		var at = Allocate( bytes.Length );
		bytes.CopyTo( data.AsSpan( at ) );
		return at;
	}

	public int Write<T>( T value ) where T : unmanaged => Write( MemoryMarshal.AsBytes( new ReadOnlySpan<T>( in value ) ) );

	public int WriteArray<T>( ReadOnlySpan<T> values, int alignment = 1 ) where T : unmanaged
	{
		Align( Math.Max( alignment, 1 ) );
		return Write( MemoryMarshal.AsBytes( values ) );
	}

	/// <summary>Null terminated UTF-8.</summary>
	public int WriteString( string text )
	{
		var at = Write( Encoding.UTF8.GetBytes( text ?? "" ) );
		Allocate( 1 );
		return at;
	}

	/// <summary>Fills space already allocated.</summary>
	public void Set<T>( int at, T value ) where T : unmanaged => MemoryMarshal.Write( data.AsSpan( at, Unsafe.SizeOf<T>() ), in value );

	/// <summary>A pointer at <paramref name="at"/> to <paramref name="target"/>.</summary>
	public void SetPointer( int at, int target ) => Set( at, target - at );

	/// <summary>An array at <paramref name="at"/>: a pointer to its first item, then how many there are. One with none points nowhere.</summary>
	public void SetArray( int at, int target, int count )
	{
		Set( at, count > 0 ? target - at : 0 );
		Set( at + 4, count );
	}

	/// <summary>Writes a string at the end and points <paramref name="at"/> to it.</summary>
	public void SetString( int at, string text ) => SetPointer( at, WriteString( text ) );
}
