using System;
using System.Buffers;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// What the runtime refuses code from a sandboxed context, whatever got past the access check: UnsafeAccessor reaches
// members by name without access checks, and native code is outside the sandbox. The same assembly works in an
// unmarked context. Fails on a runtime without the sandbox hook.
[TestClass]
[DoNotParallelize]
public class SandboxedRuntimeRefusalTest
{
	const string Source = """
		using System.Buffers;
		using System.Runtime.CompilerServices;
		using System.Runtime.InteropServices;

		public static class Accessors
		{
			// A private field of a trusted type
			[UnsafeAccessor( UnsafeAccessorKind.Field, Name = "_stringLength" )]
			static extern ref int Length( string s );
			public static int LengthOf( string s ) => Length( s );

			// The target type named by UnsafeAccessorType
			[UnsafeAccessor( UnsafeAccessorKind.Method, Name = "ToString" )]
			static extern string TextOf( [UnsafeAccessorType( "System.Text.StringBuilder, System.Private.CoreLib" )] object builder );
			public static string TextByTypeName( object builder ) => TextOf( builder );

			public static object Pool() => Acc<byte>.Shared( null );
			public static object PoolOf<T>() => Acc<T>.Shared( null );
		}

		// The IL the runtime generates for an accessor in a generic class isn't the IL of a sandboxed method
		public static class Acc<T>
		{
			[UnsafeAccessor( UnsafeAccessorKind.StaticMethod, Name = "get_Shared" )]
			public static extern ArrayPool<T> Shared( ArrayPool<T> _ );
		}
		""";

	// The same calls into the OS's own library on each platform
	static readonly string NativeSource = OperatingSystem.IsWindows() ? """
		using System.Runtime.InteropServices;

		public static unsafe class Native
		{
			// Blittable: the JIT calls it inline, without a stub
			[DllImport( "kernel32" )]
			static extern uint GetCurrentProcessId();

			// Marshalled: a stub converts the string
			[DllImport( "kernel32", CharSet = CharSet.Unicode, ExactSpelling = true )]
			static extern uint GetEnvironmentVariableW( string name, char[] buffer, uint size );

			public static uint Pid() => GetCurrentProcessId();
			public static uint PathLength() => GetEnvironmentVariableW( "PATH", null, 0 );
			public static uint Calli( nint function ) => ((delegate* unmanaged<uint>)function)();
		}
		""" : """
		using System.Runtime.InteropServices;

		public static unsafe class Native
		{
			// Blittable: the JIT calls it inline, without a stub
			[DllImport( "libc" )]
			static extern uint getpid();

			// Marshalled: a stub converts the string
			[DllImport( "libc" )]
			static extern byte* getenv( string name );

			public static uint Pid() => getpid();
			public static uint PathLength() => (uint)MemoryMarshal.CreateReadOnlySpanFromNullTerminated( getenv( "PATH" ) ).Length;
			public static uint Calli( nint function ) => ((delegate* unmanaged<uint>)function)();
		}
		""";

	static byte[] image;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release ).WithAllowUnsafe( true );
		var compilation = CSharpCompilation.Create( "package.refusalprobe", [CSharpSyntaxTree.ParseText( Source ), CSharpSyntaxTree.ParseText( NativeSource )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );
		image = stream.ToArray();
	}

	// Loads the probe into a sandboxed context, as the engine loads a package, or into a trusted one
	static void WithProbe( bool sandboxed, Action<Assembly> test )
	{
		if ( sandboxed )
		{
			var context = new LoadContext();
			try
			{
				var assembly = context.LoadWithEmbeds( image );
				Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( assembly ) ), "the package context isn't sandboxed" );
				test( assembly );
			}
			finally
			{
				context.UnloadChildren();
				context.Unload();
			}
		}
		else
		{
			var context = new AssemblyLoadContext( "trusted probe", true );
			try
			{
				test( context.LoadFromStream( new MemoryStream( image ) ) );
			}
			finally
			{
				context.Unload();
			}
		}
	}

	static object Call( Assembly assembly, string type, string method, params object[] args ) => Call( assembly.GetType( type ).GetMethod( method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static ), args );

	static object Call( MethodInfo method, params object[] args )
	{
		try
		{
			return method.Invoke( null, args );
		}
		catch ( TargetInvocationException e )
		{
			throw e.InnerException;
		}
	}

	static void AssertRefused( Action call, string what )
	{
		var e = Assert.ThrowsException<NotSupportedException>( call, what );
		StringAssert.Contains( e.Message, "sandboxed AssemblyLoadContext", what );
	}

	[TestMethod]
	public void UnsafeAccessor_IsRefused_InASandboxedContext()
	{
		Console.WriteLine( $"Runtime: {RuntimeInformation.FrameworkDescription} from {Path.GetDirectoryName( typeof( object ).Assembly.Location )}" );

		WithProbe( true, assembly =>
		{
			// Called from the package, as often as it takes to tier up the caller
			for ( int i = 0; i < 40; i++ )
			{
				AssertRefused( () => Call( assembly, "Accessors", "LengthOf", "abc" ), "a private field" );
				AssertRefused( () => Call( assembly, "Accessors", "Pool" ), "ArrayPool<byte>.get_Shared from a generic accessor" );
			}

			AssertRefused( () => Call( assembly, "Accessors", "TextByTypeName", new System.Text.StringBuilder( "abc" ) ), "UnsafeAccessorType" );
			AssertRefused( () => Call( assembly.GetType( "Accessors" ).GetMethod( "PoolOf" ).MakeGenericMethod( typeof( string ) ) ), "shared generic code" );
			AssertRefused( () => Call( assembly.GetType( "Accessors" ).GetMethod( "PoolOf" ).MakeGenericMethod( typeof( int ) ) ), "unshared generic code" );

			// Called by trusted code, directly and through a delegate
			var accessor = assembly.GetType( "Acc`1" ).MakeGenericType( typeof( byte ) ).GetMethod( "Shared" );
			AssertRefused( () => Call( accessor, [null] ), "reflection" );
			var getter = (Func<ArrayPool<byte>, ArrayPool<byte>>)accessor.CreateDelegate( typeof( Func<ArrayPool<byte>, ArrayPool<byte>> ) );
			AssertRefused( () => getter( null ), "a delegate" );
		} );
	}

	// Control: trusted modules keep UnsafeAccessor
	[TestMethod]
	public void UnsafeAccessor_Works_InATrustedContext()
	{
		WithProbe( false, assembly =>
		{
			Assert.AreEqual( 3, Call( assembly, "Accessors", "LengthOf", "abc" ) );

			Assert.AreSame( ArrayPool<byte>.Shared, Call( assembly, "Accessors", "Pool" ) );
			Assert.AreEqual( "abc", Call( assembly, "Accessors", "TextByTypeName", new System.Text.StringBuilder( "abc" ) ) );
			Assert.AreSame( ArrayPool<string>.Shared, Call( assembly.GetType( "Accessors" ).GetMethod( "PoolOf" ).MakeGenericMethod( typeof( string ) ) ) );
		} );
	}

	static nint GetCurrentProcessIdExport() => OperatingSystem.IsWindows()
		? NativeLibrary.GetExport( NativeLibrary.Load( "kernel32" ), "GetCurrentProcessId" )
		: NativeLibrary.GetExport( NativeLibrary.Load( "libc" ), "getpid" );

	[TestMethod]
	public void NativeCode_IsRefused_InASandboxedContext()
	{
		WithProbe( true, assembly =>
		{
			for ( int i = 0; i < 40; i++ )
			{
				AssertRefused( () => Call( assembly, "Native", "Pid" ), "a blittable P/Invoke" );
				AssertRefused( () => Call( assembly, "Native", "PathLength" ), "a marshalled P/Invoke" );
				AssertRefused( () => Call( assembly, "Native", "Calli", GetCurrentProcessIdExport() ), "an unmanaged function pointer" );
			}
		} );
	}

	[TestMethod]
	public void NativeCode_Works_InATrustedContext()
	{
		WithProbe( false, assembly =>
		{
			Assert.AreEqual( (uint)Environment.ProcessId, Call( assembly, "Native", "Pid" ) );
			Assert.IsTrue( (uint)Call( assembly, "Native", "PathLength" ) > 0 );
			Assert.AreEqual( (uint)Environment.ProcessId, Call( assembly, "Native", "Calli", GetCurrentProcessIdExport() ) );
		} );
	}
}
