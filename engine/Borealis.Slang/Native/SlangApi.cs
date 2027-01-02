using System.IO;
using System.Runtime.InteropServices;

namespace Borealis.Slang.Native;

/// <summary>
/// The engine's <c>slang.dll</c> through its flat C API: compile requests, entry point code and reflection. Loaded by
/// path, once; function pointers rather than a generated binding, since only these few are needed.
/// </summary>
internal static unsafe class SlangApi
{
	public const int LanguageSlang = 1;
	public const uint CompileFlagNoCodegen = 1 << 4;
	public const int WriterStandardOutput = 1;
	public const int StageVertex = 1, StagePixel = 5, StageCompute = 6, StageMesh = 13, StageAmplification = 14;
	public const int TypeKindStruct = 1, TypeKindArray = 2, TypeKindMatrix = 3, TypeKindVector = 4, TypeKindScalar = 5;
	public const int ScalarBool = 2, ScalarInt32 = 3, ScalarUInt32 = 4, ScalarFloat32 = 8;

	static readonly object loadLock = new();
	static IntPtr library;
	static readonly object sessionLock = new();
	static int sessions;

	/// <summary>Sessions rented out or being made: while any are, none is destroyed (<see cref="DestroyOwn"/>).</summary>
	static int busy;

	/// <summary>
	/// Slang's reflection uses the creating thread's AST builder. Use and destroy the session on that thread to keep
	/// reflection from accessing another session's state or a freed builder.
	/// </summary>
	[ThreadStatic] static IntPtr own;

	public static delegate* unmanaged< byte*, IntPtr > CreateSession;
	public static delegate* unmanaged< IntPtr, void > DestroySession;
	public static delegate* unmanaged< IntPtr, IntPtr > CreateCompileRequest;
	public static delegate* unmanaged< IntPtr, void > DestroyCompileRequest;
	public static delegate* unmanaged< IntPtr, IntPtr, void > SetFileSystem;
	public static delegate* unmanaged< IntPtr, uint, void > SetCompileFlags;
	public static delegate* unmanaged< IntPtr, int, IntPtr, void > SetWriter;
	public static delegate* unmanaged< IntPtr, byte**, int, int > ProcessCommandLineArguments;
	public static delegate* unmanaged< IntPtr, int, byte*, int > AddTranslationUnit;
	public static delegate* unmanaged< IntPtr, int, byte*, byte*, void > AddTranslationUnitSourceString;
	public static delegate* unmanaged< IntPtr, int, byte*, int, int > AddEntryPoint;
	public static delegate* unmanaged< IntPtr, int > Compile;
	public static delegate* unmanaged< IntPtr, byte* > GetDiagnosticOutput;
	public static delegate* unmanaged< IntPtr, int, nuint*, void* > GetEntryPointCode;
	public static delegate* unmanaged< IntPtr, int, int, IntPtr*, int > GetEntryPointCodeBlob;
	public static delegate* unmanaged< IntPtr, int, IntPtr*, int > GetTargetCodeBlob;
	public static delegate* unmanaged< IntPtr, IntPtr > GetReflection;
	public static delegate* unmanaged< IntPtr, IntPtr, IntPtr*, int > ReflectionToJson;
	public static delegate* unmanaged< void*, nuint, IntPtr > CreateBlob;

	public static delegate* unmanaged< IntPtr, byte*, IntPtr > FindTypeByName;
	public static delegate* unmanaged< IntPtr, IntPtr, byte*, IntPtr > FindFunctionByNameInType;
	public static delegate* unmanaged< IntPtr, int > TypeGetKind;
	public static delegate* unmanaged< IntPtr, uint > TypeGetFieldCount;
	public static delegate* unmanaged< IntPtr, uint, IntPtr > TypeGetFieldByIndex;
	public static delegate* unmanaged< IntPtr, int > TypeGetScalarType;
	public static delegate* unmanaged< IntPtr, uint > TypeGetRowCount;
	public static delegate* unmanaged< IntPtr, uint > TypeGetColumnCount;
	public static delegate* unmanaged< IntPtr, nuint > TypeGetElementCount;
	public static delegate* unmanaged< IntPtr, IntPtr > TypeGetElementType;
	public static delegate* unmanaged< IntPtr, byte* > TypeGetName;
	public static delegate* unmanaged< IntPtr, uint > TypeGetUserAttributeCount;
	public static delegate* unmanaged< IntPtr, uint, IntPtr > TypeGetUserAttribute;
	public static delegate* unmanaged< IntPtr, byte* > VariableGetName;
	public static delegate* unmanaged< IntPtr, IntPtr > VariableGetType;
	public static delegate* unmanaged< IntPtr, uint > VariableGetUserAttributeCount;
	public static delegate* unmanaged< IntPtr, uint, IntPtr > VariableGetUserAttribute;
	public static delegate* unmanaged< IntPtr, byte > VariableHasDefaultValue;
	public static delegate* unmanaged< IntPtr, float*, int > VariableGetDefaultValueFloat;
	public static delegate* unmanaged< IntPtr, long*, int > VariableGetDefaultValueInt;
	public static delegate* unmanaged< IntPtr, byte* > UserAttributeGetName;
	public static delegate* unmanaged< IntPtr, uint > UserAttributeGetArgumentCount;
	public static delegate* unmanaged< IntPtr, uint, int*, int > UserAttributeGetArgumentValueInt;
	public static delegate* unmanaged< IntPtr, uint, float*, int > UserAttributeGetArgumentValueFloat;
	public static delegate* unmanaged< IntPtr, uint, nuint*, byte* > UserAttributeGetArgumentValueString;

	/// <summary>
	/// Most global sessions made at once: each compiles on one thread at a time (Slang's sessions aren't thread-safe), so
	/// this many compiles run in parallel. Each holds Slang's core module.
	/// </summary>
	public static int MaxSessions { get; set; } = Math.Clamp( Environment.ProcessorCount / 2, 1, 8 );

	/// <summary>
	/// Rent this worker's session, creating it on the calling thread if necessary. Creation waits for room under
	/// <see cref="MaxSessions"/>.
	/// </summary>
	public static IntPtr Rent( string directory )
	{
		if ( !SlangWorkers.OnCompileThread ) throw new InvalidOperationException( "Slang compiles run on the compile threads (SlangWorkers.Run)" );
		Load( directory );
		lock ( sessionLock )
		{
			if ( own != IntPtr.Zero )
			{
				busy++;
				return own;
			}

			while ( sessions >= MaxSessions ) System.Threading.Monitor.Wait( sessionLock );
			sessions++;
			busy++;
		}

		var made = CreateSession( null );
		if ( made != IntPtr.Zero ) return own = made;
		lock ( sessionLock )
		{
			sessions--;
			busy--;
			System.Threading.Monitor.PulseAll( sessionLock );
		}

		throw new InvalidOperationException( "Slang didn't create a session" );
	}

	/// <summary>Global sessions alive now, rented or idle, for tests and reports.</summary>
	public static int Sessions
	{
		get
		{
			lock ( sessionLock ) return sessions;
		}
	}

	/// <summary>Sessions rented out or being made now (none is destroyed while any are), for tests.</summary>
	public static int InUse
	{
		get
		{
			lock ( sessionLock ) return busy;
		}
	}

	/// <summary>
	/// Release this worker's session if all sessions are idle and more than <paramref name="keep"/> exist.
	/// Returns true when the worker has no session. Slang shares state between sessions during compilation and teardown.
	/// </summary>
	public static bool DestroyOwn( int keep )
	{
		lock ( sessionLock )
		{
			if ( own == IntPtr.Zero ) return true;
			if ( sessions <= keep || busy > 0 ) return false;
			DestroySession( own );
			own = IntPtr.Zero;
			sessions--;
			System.Threading.Monitor.PulseAll( sessionLock );
			return true;
		}
	}

	/// <summary>Give back the session <see cref="Rent"/> gave this thread, for its next compile.</summary>
	public static void Return( IntPtr session )
	{
		lock ( sessionLock )
		{
			busy--;
			System.Threading.Monitor.PulseAll( sessionLock );
		}
	}

	/// <summary>
	/// The release of the Slang in <paramref name="directory"/> (<c>spGetBuildTagString</c>), the same on every
	/// platform; null when there's none there.
	/// </summary>
	public static string BuildTag( string directory )
	{
		try
		{
			Load( directory );
		}
		catch ( Exception e ) when ( e is FileNotFoundException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException )
		{
			return null;
		}

		return NativeLibrary.TryGetExport( library, "spGetBuildTagString", out var tag ) ? String( ((delegate* unmanaged< byte* >)tag)() ) : null;
	}

	/// <summary>Load <c>slang.dll</c> (or the <c>slang-compiler.dll</c> it forwards to) from <paramref name="directory"/>, once.</summary>
	static void Load( string directory )
	{
		lock ( loadLock )
		{
			if ( library != IntPtr.Zero ) return;

			var name = OperatingSystem.IsWindows() ? "slang.dll" : OperatingSystem.IsMacOS() ? "libslang.dylib" : "libslang.so";
			var path = Path.Combine( directory, name );
			if ( !File.Exists( path ) ) throw new FileNotFoundException( $"The engine's Slang isn't at {path}", path );

			// On Windows slang.dll only forwards its exports to slang-compiler.dll, and Wine (Proton) can't resolve
			// them through it. Load the compiler itself when it's there.
			var compiler = Path.Combine( directory, "slang-compiler.dll" );
			if ( OperatingSystem.IsWindows() && File.Exists( compiler ) ) path = compiler;

			// Mimalloc reads this setting when Slang loads. Immediate purging lets an idle compiler return memory
			// without waiting for another allocation.
			const string PurgeDelay = "MIMALLOC_PURGE_DELAY";
			var setPurge = Environment.GetEnvironmentVariable( PurgeDelay ) is null;
			var handle = IntPtr.Zero;
			if ( setPurge ) Environment.SetEnvironmentVariable( PurgeDelay, "0" );
			try
			{
				// Slang loads its SPIR-V backend by name. An older Vulkan SDK on PATH may lack -Xspirv-opt.
				if ( OperatingSystem.IsWindows() ) NativeLibrary.Load( Path.Combine( directory, "slang-glslang.dll" ) );
				handle = NativeLibrary.Load( path );
				LoadExports( handle );
				library = handle;
			}
			catch
			{
				if ( handle != IntPtr.Zero ) NativeLibrary.Free( handle );
				throw;
			}
			finally
			{
				if ( setPurge ) Environment.SetEnvironmentVariable( PurgeDelay, null );
			}
		}

		static void LoadExports( IntPtr handle )
		{
			IntPtr Export( string name ) => NativeLibrary.GetExport( handle, name );
			CreateSession = (delegate* unmanaged< byte*, IntPtr >)Export( "spCreateSession" );
			DestroySession = (delegate* unmanaged< IntPtr, void >)Export( "spDestroySession" );
			CreateCompileRequest = (delegate* unmanaged< IntPtr, IntPtr >)Export( "spCreateCompileRequest" );
			DestroyCompileRequest = (delegate* unmanaged< IntPtr, void >)Export( "spDestroyCompileRequest" );
			SetFileSystem = (delegate* unmanaged< IntPtr, IntPtr, void >)Export( "spSetFileSystem" );
			SetCompileFlags = (delegate* unmanaged< IntPtr, uint, void >)Export( "spSetCompileFlags" );
			SetWriter = (delegate* unmanaged< IntPtr, int, IntPtr, void >)Export( "spSetWriter" );
			ProcessCommandLineArguments = (delegate* unmanaged< IntPtr, byte**, int, int >)Export( "spProcessCommandLineArguments" );
			AddTranslationUnit = (delegate* unmanaged< IntPtr, int, byte*, int >)Export( "spAddTranslationUnit" );
			AddTranslationUnitSourceString = (delegate* unmanaged< IntPtr, int, byte*, byte*, void >)Export( "spAddTranslationUnitSourceString" );
			AddEntryPoint = (delegate* unmanaged< IntPtr, int, byte*, int, int >)Export( "spAddEntryPoint" );
			Compile = (delegate* unmanaged< IntPtr, int >)Export( "spCompile" );
			GetDiagnosticOutput = (delegate* unmanaged< IntPtr, byte* >)Export( "spGetDiagnosticOutput" );
			GetEntryPointCode = (delegate* unmanaged< IntPtr, int, nuint*, void* >)Export( "spGetEntryPointCode" );
			GetEntryPointCodeBlob = (delegate* unmanaged< IntPtr, int, int, IntPtr*, int >)Export( "spGetEntryPointCodeBlob" );
			GetTargetCodeBlob = (delegate* unmanaged< IntPtr, int, IntPtr*, int >)Export( "spGetTargetCodeBlob" );
			GetReflection = (delegate* unmanaged< IntPtr, IntPtr >)Export( "spGetReflection" );
			ReflectionToJson = (delegate* unmanaged< IntPtr, IntPtr, IntPtr*, int >)Export( "spReflection_ToJson" );
			CreateBlob = (delegate* unmanaged< void*, nuint, IntPtr >)Export( "slang_createBlob" );

			FindTypeByName = (delegate* unmanaged< IntPtr, byte*, IntPtr >)Export( "spReflection_FindTypeByName" );
			FindFunctionByNameInType = (delegate* unmanaged< IntPtr, IntPtr, byte*, IntPtr >)Export( "spReflection_FindFunctionByNameInType" );
			TypeGetKind = (delegate* unmanaged< IntPtr, int >)Export( "spReflectionType_GetKind" );
			TypeGetFieldCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionType_GetFieldCount" );
			TypeGetFieldByIndex = (delegate* unmanaged< IntPtr, uint, IntPtr >)Export( "spReflectionType_GetFieldByIndex" );
			TypeGetScalarType = (delegate* unmanaged< IntPtr, int >)Export( "spReflectionType_GetScalarType" );
			TypeGetRowCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionType_GetRowCount" );
			TypeGetColumnCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionType_GetColumnCount" );
			TypeGetElementCount = (delegate* unmanaged< IntPtr, nuint >)Export( "spReflectionType_GetElementCount" );
			TypeGetElementType = (delegate* unmanaged< IntPtr, IntPtr >)Export( "spReflectionType_GetElementType" );
			TypeGetName = (delegate* unmanaged< IntPtr, byte* >)Export( "spReflectionType_GetName" );
			TypeGetUserAttributeCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionType_GetUserAttributeCount" );
			TypeGetUserAttribute = (delegate* unmanaged< IntPtr, uint, IntPtr >)Export( "spReflectionType_GetUserAttribute" );
			VariableGetName = (delegate* unmanaged< IntPtr, byte* >)Export( "spReflectionVariable_GetName" );
			VariableGetType = (delegate* unmanaged< IntPtr, IntPtr >)Export( "spReflectionVariable_GetType" );
			VariableGetUserAttributeCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionVariable_GetUserAttributeCount" );
			VariableGetUserAttribute = (delegate* unmanaged< IntPtr, uint, IntPtr >)Export( "spReflectionVariable_GetUserAttribute" );
			VariableHasDefaultValue = (delegate* unmanaged< IntPtr, byte >)Export( "spReflectionVariable_HasDefaultValue" );
			VariableGetDefaultValueFloat = (delegate* unmanaged< IntPtr, float*, int >)Export( "spReflectionVariable_GetDefaultValueFloat" );
			VariableGetDefaultValueInt = (delegate* unmanaged< IntPtr, long*, int >)Export( "spReflectionVariable_GetDefaultValueInt" );
			UserAttributeGetName = (delegate* unmanaged< IntPtr, byte* >)Export( "spReflectionUserAttribute_GetName" );
			UserAttributeGetArgumentCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionUserAttribute_GetArgumentCount" );
			UserAttributeGetArgumentValueInt = (delegate* unmanaged< IntPtr, uint, int*, int >)Export( "spReflectionUserAttribute_GetArgumentValueInt" );
			UserAttributeGetArgumentValueFloat = (delegate* unmanaged< IntPtr, uint, float*, int >)Export( "spReflectionUserAttribute_GetArgumentValueFloat" );
			UserAttributeGetArgumentValueString = (delegate* unmanaged< IntPtr, uint, nuint*, byte* >)Export( "spReflectionUserAttribute_GetArgumentValueString" );
		}
	}

	/// <summary>A null-terminated UTF-8 string as a .NET string; null for a null pointer.</summary>
	public static string String( byte* text ) => text is null ? null : Marshal.PtrToStringUTF8( (IntPtr)text );

	/// <summary>An <c>ISlangBlob</c>'s bytes, then release it.</summary>
	public static byte[] ReadBlob( IntPtr blob )
	{
		if ( blob == IntPtr.Zero ) return null;
		var vtable = *(IntPtr**)blob;
		var release = (delegate* unmanaged< IntPtr, uint >)vtable[2];
		var pointer = (delegate* unmanaged< IntPtr, void* >)vtable[3];
		var size = (delegate* unmanaged< IntPtr, nuint >)vtable[4];
		var data = new ReadOnlySpan<byte>( pointer( blob ), (int)size( blob ) ).ToArray();
		release( blob );
		return data;
	}
}
