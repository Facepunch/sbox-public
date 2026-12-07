using System.Runtime.InteropServices;
using System.Text;

namespace Sandbox;

/// <summary>
/// A borrowed byte range or a native result with an allocation to release after copying.
/// </summary>
[StructLayout( LayoutKind.Sequential )]
internal readonly struct InteropData
{
	private readonly IntPtr data;
	private readonly int byteLength;
	private readonly uint needsFree;

	/// <summary>
	/// Borrow a pinned managed byte range for one native call.
	/// </summary>
	internal unsafe InteropData( byte* data, int byteLength ) : this( data, byteLength, 0 )
	{
	}

	private unsafe InteropData( byte* data, int byteLength, uint needsFree )
	{
		this.data = (IntPtr)data;
		this.byteLength = byteLength;
		this.needsFree = needsFree;
	}

	/// <summary>
	/// Encode a managed callback result into a terminated allocation the native caller takes over.
	/// </summary>
	internal static unsafe InteropData FromCallbackString( string text )
	{
		if ( text is null )
			return default;

		int length = Encoding.UTF8.GetByteCount( text );
		var data = NativeEngine.InteropMemory.Alloc( (ulong)length + 1 );
		if ( data == IntPtr.Zero )
			throw new OutOfMemoryException();

		try
		{
			Encoding.UTF8.GetBytes( text, new Span<byte>( (void*)data, length ) );
			((byte*)data)[length] = 0;
			return new InteropData( (byte*)data, length, 1 );
		}
		catch
		{
			NativeEngine.InteropMemory.Free( data );
			throw;
		}
	}

	/// <summary>
	/// Decode the UTF-8 result and release any owned storage.
	/// </summary>
	internal string TakeString()
	{
		try
		{
			return Interop.GetString( data, byteLength );
		}
		finally
		{
			Free();
		}
	}

	/// <summary>
	/// As <see cref="TakeString"/>, through <see cref="Interop.GetCachedString(IntPtr, int)"/>: for the short names native
	/// returns again and again, so a repeat allocates nothing.
	/// </summary>
	internal string TakeCachedString()
	{
		try
		{
			return Interop.GetCachedString( data, byteLength );
		}
		finally
		{
			Free();
		}
	}

	/// <summary>
	/// Copy the native bytes into a managed array and release any owned storage.
	/// </summary>
	internal unsafe T[] TakeArray<T>() where T : unmanaged
	{
		try
		{
			if ( data == IntPtr.Zero )
				return null;

			if ( byteLength < 0 || byteLength % sizeof( T ) != 0 )
				throw new InvalidOperationException( $"Native byte length {byteLength} is invalid for element size {sizeof( T )}." );

			return new ReadOnlySpan<T>( (void*)data, byteLength / sizeof( T ) ).ToArray();
		}
		finally
		{
			Free();
		}
	}

	private void Free()
	{
		if ( needsFree != 0 )
		{
			NativeEngine.InteropMemory.Free( data );
		}
	}
}
