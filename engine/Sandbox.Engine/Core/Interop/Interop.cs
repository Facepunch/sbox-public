using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Sandbox;

internal unsafe static partial class Interop
{
	private static Logger log = Logging.GetLogger();

	const int maxNativeString = 1024 * 1024 * 64; // a 64mb string sounds sensible!

	/// <summary>
	/// Throw helpers for the generated bindings. Keeping the throw (and its message formatting) out
	/// of the generated methods keeps their bodies tiny, so they inline well and JIT fast.
	/// </summary>
	[System.Diagnostics.CodeAnalysis.DoesNotReturn]
	public static void ThrowNullSelf( string className, string methodName )
	{
		throw new System.NullReferenceException( $"{className} was null when calling {methodName}" );
	}

	[System.Diagnostics.CodeAnalysis.DoesNotReturn]
	public static void ThrowNull( string className )
	{
		throw new System.NullReferenceException( $"{className} was null" );
	}

	[System.Diagnostics.CodeAnalysis.DoesNotReturn]
	public static void ThrowNullFunctionPointer()
	{
		throw new System.Exception( "Function Pointer Is Null" );
	}

	/// <summary>
	/// Decode a null-terminated UTF-8 string.
	/// </summary>
	public static string GetString( IntPtr pointer )
	{
		if ( pointer == IntPtr.Zero )
			return null;

		// Uses the runtime's vectorized strlen to find the null terminator
		var span = MemoryMarshal.CreateReadOnlySpanFromNullTerminated( (byte*)pointer );
		if ( span.Length >= maxNativeString )
		{
			Log.Warning( "Really long, or really invalid string detected" );
			return null;
		}

		return Encoding.UTF8.GetString( span );
	}

	/// <summary>
	/// As <see cref="GetString(IntPtr)"/>, for the short names native passes again and again (animation events' types and
	/// attachments): the same text gives the same string, from a small per-thread cache, so a repeat allocates nothing.
	/// </summary>
	public static string GetCachedString( IntPtr pointer )
	{
		if ( pointer == IntPtr.Zero )
			return null;

		var span = MemoryMarshal.CreateReadOnlySpanFromNullTerminated( (byte*)pointer );
		if ( span.Length > CachedStringBytes )
		{
			if ( span.Length >= maxNativeString )
			{
				Log.Warning( "Really long, or really invalid string detected" );
				return null;
			}

			return Encoding.UTF8.GetString( span );
		}

		return GetCachedString( span );
	}

	/// <summary>
	/// As <see cref="GetCachedString(IntPtr)"/>, for exactly the supplied number of UTF-8 bytes.
	/// </summary>
	public static string GetCachedString( IntPtr pointer, int byteLen )
	{
		if ( pointer == IntPtr.Zero || byteLen < 0 )
			return null;

		return GetCachedString( new ReadOnlySpan<byte>( (byte*)pointer, byteLen ) );
	}

	static string GetCachedString( ReadOnlySpan<byte> span )
	{
		if ( span.IsEmpty )
			return string.Empty;
		if ( span.Length > CachedStringBytes )
			return Encoding.UTF8.GetString( span );

		var cache = cachedStrings ??= new CachedString[CachedStrings];
		for ( int i = 0; i < cache.Length; i++ )
		{
			if ( cache[i].Utf8 is { } utf8 && span.SequenceEqual( utf8 ) ) return cache[i].Text;
		}

		var text = Encoding.UTF8.GetString( span );
		cache[cachedStringNext] = new CachedString( span.ToArray(), text );
		cachedStringNext = (cachedStringNext + 1) % CachedStrings;
		return text;
	}

	const int CachedStrings = 64, CachedStringBytes = 64;
	readonly record struct CachedString( byte[] Utf8, string Text );
	[ThreadStatic, SkipHotload] static CachedString[] cachedStrings;
	[ThreadStatic, SkipHotload] static int cachedStringNext;

	/// <summary>
	/// Decode exactly the supplied number of UTF-8 bytes, including embedded null characters.
	/// </summary>
	public static string GetString( IntPtr pointer, int byteLen )
	{
		if ( pointer == IntPtr.Zero || byteLen < 0 )
			return null;

		if ( byteLen == 0 )
			return string.Empty;

		return Encoding.UTF8.GetString( (byte*)pointer, byteLen );
	}

	/// <summary>
	/// Convert a native utf pointer to a string
	/// </summary>
	public static string GetWString( IntPtr pointer )
	{
		if ( pointer == IntPtr.Zero )
			return null;

		return Marshal.PtrToStringUni( pointer );
	}

	/// <summary>
	/// Convert a native utf pointer to a string
	/// </summary>
	public static string GetWString( IntPtr pointer, int byteLen )
	{
		if ( pointer == IntPtr.Zero || byteLen < 0 )
			return null;

		if ( byteLen == 0 )
			return string.Empty;

		return Marshal.PtrToStringUni( pointer, byteLen / sizeof( char ) );
	}

	public unsafe ref struct InteropString
	{
		public IntPtr Pointer;
		private bool heap;

		public InteropString( string str )
		{
			if ( str is null )
				return;

			AllocateOnHeap( str, Encoding.UTF8.GetByteCount( str ) );
		}

		/// <summary>
		/// Marshal using a caller-provided buffer - the generated bindings pass a stackalloc, so
		/// typical strings never touch the heap allocator. Falls back to the heap when the encoded
		/// string doesn't fit. The buffer must outlive this struct.
		/// </summary>
		public InteropString( string str, Span<byte> buffer )
		{
			if ( str is null )
				return;

			// UTF8 is at most 3 bytes per char, so this guarantees a fit without counting first
			if ( (long)str.Length * 3 + 1 <= buffer.Length )
			{
				UseBuffer( str, buffer );
				return;
			}

			int byteCount = Encoding.UTF8.GetByteCount( str );
			if ( byteCount < buffer.Length )
			{
				UseBuffer( str, buffer );
				return;
			}

			AllocateOnHeap( str, byteCount );
		}

		private void UseBuffer( string str, Span<byte> buffer )
		{
			int nb = Encoding.UTF8.GetBytes( str, buffer );
			buffer[nb] = 0;
			Pointer = (IntPtr)Unsafe.AsPointer( ref MemoryMarshal.GetReference( buffer ) );
		}

		private void AllocateOnHeap( string str, int byteCount )
		{
			byte* mem = (byte*)NativeMemory.Alloc( (uint)byteCount + 1 );

			fixed ( char* src = str )
			{
				Encoding.UTF8.GetBytes( src, str.Length, mem, byteCount );
			}

			mem[byteCount] = 0;
			Pointer = (IntPtr)mem;
			heap = true;
		}

		public void Free()
		{
			if ( heap )
			{
				NativeMemory.Free( (void*)Pointer );
				heap = false;
			}

			Pointer = default;
		}
	}

	/// <summary>
	/// Called by the binding system to log an exception when calling a binding
	/// </summary>
	public static void BindingException( string ClassName, string MethodName, Exception e )
	{
		try
		{
			log.Error( e, $"{ClassName}.{MethodName}: {e.Message}" );
		}
		catch ( Exception e2 )
		{
			System.Diagnostics.Debug.WriteLine( "Exception thrown when logging exception: {0}", e2 );
			System.Diagnostics.Debug.WriteLine( "Original exception: {0}", e );
		}
	}

	internal static void NativeAssemblyLoadFailed( string libraryName )
	{
		int errorCode = Marshal.GetLastSystemError();
		string errorMessage = $"Failed to load native library '{libraryName}'. Error Code: {errorCode}";

		throw new NativeAssemblyLoadException( errorMessage, errorCode );
	}

	/// <summary>
	/// Converts a base library name to its platform-specific filename.
	/// e.g. "engine2" → "engine2.dll" (Windows), "libengine2.so" (Linux), "libengine2.dylib" (macOS)
	/// </summary>
	internal static string GetNativeLibraryName( string baseName )
	{
		var dir = System.IO.Path.GetDirectoryName( baseName ) ?? "";
		var name = System.IO.Path.GetFileNameWithoutExtension( baseName );

		var platformName = true switch
		{
			_ when OperatingSystem.IsWindows() => $"{name}.dll",
			_ when OperatingSystem.IsLinux() => $"lib{name}.so",
			_ when OperatingSystem.IsMacOS() => $"lib{name}.dylib",
			_ => throw new PlatformNotSupportedException()
		};

		return string.IsNullOrEmpty( dir )
			? platformName
			: System.IO.Path.Combine( dir, platformName );
	}
}

internal class NativeAssemblyLoadException : Exception
{
	public int ErrorCode { get; }

	public NativeAssemblyLoadException( string message, int errorCode ) : base( message )
	{
		ErrorCode = errorCode;
	}

	public override string ToString()
	{
		return $"{base.ToString()}, ErrorCode: {ErrorCode}";
	}
}
