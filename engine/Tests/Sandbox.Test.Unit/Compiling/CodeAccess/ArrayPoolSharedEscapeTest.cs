using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Engine;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// Package code that calls ArrayPool<T>.Shared itself, loaded the way the engine loads a package. The runtime gives
// sandboxed code a pool of its own: an array is never pooled between a package and trusted code, and a package never
// rents an array that trusted code held. A runtime without the sandbox hook loads the package unsandboxed, so the tests
// that call it fail there; the trusted-code test holds on both runtimes.
[TestClass]
[DoNotParallelize]
public class ArrayPoolSandboxTest
{
	const int Length = 4096;

	const string Source = """
		using System.Buffers;

		public static class Probe
		{
			public static byte[] Kept;

			// What an exploit does: return the array and keep using it
			public static byte[] RentReturnKeep( int length )
			{
				var array = ArrayPool<byte>.Shared.Rent( length );
				ArrayPool<byte>.Shared.Return( array );
				Kept = array;
				return array;
			}

			public static byte[] Rent( int length ) => ArrayPool<byte>.Shared.Rent( length );
			public static void Return( byte[] array ) => ArrayPool<byte>.Shared.Return( array );

			public static object Pool() => ArrayPool<byte>.Shared;
			public static object PoolOf<T>() => ArrayPool<T>.Shared;
			public static System.Func<object> PoolGetter() => () => ArrayPool<byte>.Shared;

			// An interface member that Shared implements, inherited
			static object Mapped<T>() where T : IShared => T.Shared;
			public static object MappedPool() => Mapped<Pool>();
		}

		public interface IShared { static abstract ArrayPool<byte> Shared { get; } }

		public class Pool : ArrayPool<byte>, IShared
		{
			public override byte[] Rent( int length ) => null;
			public override void Return( byte[] array, bool clearArray = false ) { }
		}
		""";

	static LoadContext context;
	static PackageLoad load;

	static Type probe => load.Assembly.GetType( "Probe" );

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release );
		var compilation = CSharpCompilation.Create( "package.arraypoolprobe", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		context = new LoadContext();
		load = new PackageLoad( context, stream.ToArray() );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		context?.UnloadChildren();
		context?.Unload();
	}

	static T Call<T>( string name, params object[] args ) => (T)probe.GetMethod( name ).Invoke( null, args );

	[TestMethod]
	public void ReturnedPackageArray_IsNeverRentedByTrustedCode()
	{
		var kept = Call<byte[]>( "RentReturnKeep", Length );
		var rented = ArrayPool<byte>.Shared.Rent( Length );
		ArrayPool<byte>.Shared.Return( rented );

		Assert.AreNotSame( kept, rented, "Trusted code rented the array a package returned and kept" );
	}

	[TestMethod]
	public void ReturnedTrustedArray_IsNeverRentedByPackage()
	{
		// A marker no earlier renter of the package's pool, which doesn't clear, leaves by chance
		var marker = "TRUSTED!"u8.ToArray();
		var secret = ArrayPool<byte>.Shared.Rent( Length );
		for ( var i = 0; i < secret.Length; i++ ) secret[i] = marker[i % marker.Length];
		ArrayPool<byte>.Shared.Return( secret );

		var rented = Call<byte[]>( "Rent", Length );
		Call<object>( "Return", rented );

		Assert.AreNotSame( secret, rented, "A package rented an array trusted code returned" );
		Assert.IsTrue( rented.AsSpan().IndexOf( marker ) < 0, "A package rented an array with trusted code's data in it" );
	}

	// The package's pool hands out a reused array as its last renter left it, which may be the package itself, but never an
	// array the trusted pool ever held, so never what trusted code wrote. Every size the pools keep, some rented twice.
	[TestMethod]
	public void PackageRent_NeverHoldsWhatTheTrustedPoolHeld()
	{
		var marker = "TRUSTED!"u8.ToArray();
		var trusted = new System.Collections.Generic.HashSet<byte[]>( System.Collections.Generic.ReferenceEqualityComparer.Instance );
		for ( var size = 16; size <= 1 << 20; size *= 2 )
		{
			for ( var i = 0; i < 4; i++ )
			{
				var array = ArrayPool<byte>.Shared.Rent( size );
				for ( var j = 0; j < array.Length; j++ ) array[j] = marker[j % marker.Length];
				trusted.Add( array );
			}
		}
		foreach ( var array in trusted ) ArrayPool<byte>.Shared.Return( array );

		for ( var size = 16; size <= 1 << 20; size *= 2 )
		{
			for ( var round = 0; round < 2; round++ )
			{
				var rented = Call<byte[]>( "Rent", size );
				Assert.IsFalse( trusted.Contains( rented ), $"A package rented a {rented.Length} byte array the trusted pool held" );
				Assert.IsTrue( rented.AsSpan().IndexOf( marker ) < 0, $"A package rented a {rented.Length} byte array holding what trusted code wrote" );
				Call<object>( "Return", rented );
			}
		}
	}

	[TestMethod]
	public void Package_GetsItsOwnPool()
	{
		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( probe.Assembly ) ), "The package's context isn't sandboxed" );

		Assert.AreNotSame( ArrayPool<byte>.Shared, Call<object>( "Pool" ) );
		Assert.AreNotSame( ArrayPool<byte>.Shared, Call<Func<object>>( "PoolGetter" )() );
		Assert.AreNotSame( ArrayPool<byte>.Shared, Call<object>( "MappedPool" ) );

		// Unshared and shared generic code
		Assert.AreNotSame( ArrayPool<int>.Shared, probe.GetMethod( "PoolOf" ).MakeGenericMethod( typeof( int ) ).Invoke( null, null ) );
		Assert.AreNotSame( ArrayPool<string>.Shared, probe.GetMethod( "PoolOf" ).MakeGenericMethod( typeof( string ) ).Invoke( null, null ) );
		Assert.AreSame( Call<object>( "Pool" ), probe.GetMethod( "PoolOf" ).MakeGenericMethod( typeof( byte ) ).Invoke( null, null ) );
	}

	// A script's ArrayPool<T>.Shared is the package's pool. Breen compiles script bodies as trusted code, which the runtime
	// doesn't redirect, so the script resolver binds the name to this pool (ScriptSystemTests has the rest)
	[TestMethod]
	public void Script_GetsThePackagePool()
	{
		var previous = GlobalContext.Current;
		var library = new TypeLibrary();
		library.AddIntrinsicTypes();
		GlobalContext.Current = new GlobalContext { TypeLibrary = library };
		try
		{
			var pool = GlobalContext.Current.Scripting.Run<object>( "return System.Buffers.ArrayPool<byte>.Shared;" );

			Assert.AreSame( Call<object>( "Pool" ), pool );
			Assert.AreNotSame( ArrayPool<byte>.Shared, pool );
		}
		finally
		{
			GlobalContext.Current = previous;
		}
	}

	[TestMethod]
	public void TrustedCode_KeepsTheSharedPool()
	{
		var first = ArrayPool<byte>.Shared.Rent( Length );
		ArrayPool<byte>.Shared.Return( first );
		var second = ArrayPool<byte>.Shared.Rent( Length );
		ArrayPool<byte>.Shared.Return( second );

		Assert.AreSame( first, second );
	}
}

// ArrayPool<T>.Shared passes the check however it's spelled: the runtime gives package code a pool of its own
// (ArrayPoolSandboxTest). The interpolation handler still rents from the process wide pool.
[TestClass]
[DoNotParallelize]
public class ArrayPoolSharedEscapeTest
{
	static CodeAccessGate.Result Verify( string source )
	{
		var result = CodeAccessGate.Verify( source, runGenerator: false );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		return result;
	}

	[DataTestMethod]
	[DataRow( "using System.Buffers; public static class P { public static int[] M() => ArrayPool<int>.Shared.Rent( 1 ); }" )]
	[DataRow( "using AP = System.Buffers.ArrayPool<int>; public static class P { public static int[] M() => AP.Shared.Rent( 1 ); }" )]
	[DataRow( "using static System.Buffers.ArrayPool<int>; public static class P { public static int[] M() => Shared.Rent( 1 ); }" )]
	public void ArrayPoolShared_Is_Allowed( string source )
	{
		var result = Verify( source );

		Assert.AreEqual( 0, result.Denied.Count, $"ArrayPool.Shared must pass: {result}" );
	}

	// A copy of the handler keeps its rented array after the original returns it
	[TestMethod]
	public void InterpolationHandler_Is_Rejected()
	{
		var result = Verify( "using System.Runtime.CompilerServices; public static class P { public static string M() { var h = new DefaultInterpolatedStringHandler( 0, 0 ); var c = h; h.ToStringAndClear(); return c.ToString(); } }" );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( "DefaultInterpolatedStringHandler" ) ), $"Expected a handler access error: {result}" );
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static string M( int x ) => $\"v{x}\"; }" )]
	[DataRow( "public static class P { public static string M( int x ) => string.Create( System.Globalization.CultureInfo.InvariantCulture, $\"v{x}\" ); }" )]
	[DataRow( "public static class P { public static string M( int x ) => string.Create( System.Globalization.CultureInfo.InvariantCulture, stackalloc char[16], $\"v{x}\" ); }" )]
	public void StringInterpolation_Is_Allowed( string source )
	{
		var result = Verify( source );

		Assert.AreEqual( 0, result.Denied.Count, $"Control must pass: {result}" );
	}

	[TestMethod]
	public void InterpolationHandler_Passed_By_Name_Is_Rejected()
	{
		var result = Verify( "using System.Runtime.CompilerServices; public static class P { public static string M() { var h = new DefaultInterpolatedStringHandler( 0, 0 ); return string.Create( null, ref h ); } }" );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( "DefaultInterpolatedStringHandler" ) ), $"Expected a handler access error: {result}" );
	}
}
