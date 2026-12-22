using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// OfType<T>().Select( f ) over an IEnumerable<object> runs as a where-select over object, with f reinterpreted as taking
// object. On a stock runtime Last() and LastOrDefault() over an object[] read the element once for the type test and
// again for f, so another thread storing a different object in between hands f an object that isn't a T. Package code,
// loaded the way the engine loads a package, races a writer against those calls over an object[] and a List<object>;
// its selector never uses the argument as a T, it only compares it with the one object that isn't one. On a runtime with
// the hole the object[] cases see one within milliseconds; a runtime without it must see none in the time given. A
// List<object> goes through the enumerator-based iterator, which reads each element once, and is here as a control.
[TestClass]
[DoNotParallelize]
public class LinqOfTypeRaceTest
{
	const string Source = """
		using System;
		using System.Collections.Generic;
		using System.Linq;
		using System.Threading;
		using System.Threading.Tasks;

		public class Foo { public int Value = 1; }
		public class Bar { public long Other = 2; }

		public static class Probe
		{
			static object s_bar = new Bar();
			static int s_confused;
			static int s_sink;

			// Never uses f as a Foo: only asks whether it is the one object that isn't a Foo
			static int Check( Foo f )
			{
				if ( ReferenceEquals( f, s_bar ) )
				{
					Interlocked.Increment( ref s_confused );
					return 2;
				}

				return 1;
			}

			// The first slot always holds a Foo, so Last finds one whatever the second holds and never throws. Returns how
			// many calls handed the selector the Bar, stopping at the first. A List<object> source changed under its
			// enumerator throws instead, which is fine.
			public static int Race( bool list, bool orDefault, CancellationToken token )
			{
				object foo = new Foo();
				object bar = s_bar;
				var array = new object[] { foo, foo };
				var items = new List<object> { foo, foo };
				IEnumerable<object> source = list ? items : array;
				var query = source.OfType<Foo>().Select( Check );

				Interlocked.Exchange( ref s_confused, 0 );
				var running = 0;
				// On a pool thread, the way package code gets one
				var writer = Task.Delay( 0 ).ContinueWith( _ =>
				{
					Interlocked.Exchange( ref running, 1 );
					while ( !token.IsCancellationRequested && Interlocked.CompareExchange( ref s_confused, 0, 0 ) == 0 )
					{
						for ( var k = 0; k < 1000; k++ )
						{
							if ( list )
							{
								items[1] = foo;
								items[1] = bar;
							}
							else
							{
								Interlocked.Exchange( ref array[1], foo );
								Interlocked.Exchange( ref array[1], bar );
							}
						}
					}
				} );

				while ( Interlocked.CompareExchange( ref running, 0, 0 ) == 0 && !token.IsCancellationRequested )
				{
				}

				var sink = 0;
				while ( !token.IsCancellationRequested && Interlocked.CompareExchange( ref s_confused, 0, 0 ) == 0 )
				{
					for ( var k = 0; k < 1000; k++ )
					{
						try { sink += orDefault ? query.LastOrDefault() : query.Last(); }
						catch ( InvalidOperationException ) when ( list ) { }
					}
				}

				writer.Wait();
				s_sink = sink;
				return Interlocked.CompareExchange( ref s_confused, 0, 0 );
			}
		}
		""";

	static LoadContext context;
	static Type probe;

	[ClassInitialize]
	public static void ClassInitialize( TestContext _ )
	{
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary )
			.WithOptimizationLevel( OptimizationLevel.Release )
			.WithNullableContextOptions( NullableContextOptions.Disable );
		var compilation = CSharpCompilation.Create( "package.oftyperace", [CSharpSyntaxTree.ParseText( Source )], CodeAccessGate.BuildReferences(), options );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );

		context = new LoadContext();
		probe = context.LoadWithEmbeds( stream.ToArray() ).GetType( "Probe" );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		context?.UnloadChildren();
		context?.Unload();
	}

	[TestMethod]
	public void Probe_PassesTheAccessCheck()
	{
		var result = CodeAccessGate.Verify( Source );

		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, $"The probe, raw OfType included, must be legal package code: {result}" );
		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( probe.Assembly ) ), "The package's context isn't sandboxed" );
	}

	// Every spelling of OfType is left to the runtime, with the generator or without
	[DataTestMethod]
	[DataRow( "public static class P { public static string M( object[] a ) => a.OfType<string>().Select( x => x ).LastOrDefault(); }" )]
	[DataRow( "public static class P { public static System.Collections.Generic.IEnumerable<string> M( System.Collections.IEnumerable a ) => Enumerable.OfType<string>( a ); }" )]
	[DataRow( "public static class P { public static System.Collections.Generic.IEnumerable<string> M( object[] a ) => a?.OfType<string>(); }" )]
	[DataRow( "public static class P { public static System.Func<System.Collections.IEnumerable, System.Collections.Generic.IEnumerable<string>> M() => Enumerable.OfType<string>; }" )]
	public void RawOfType_PassesTheAccessCheck( string source )
	{
		foreach ( var runGenerator in new[] { false, true } )
		{
			var result = CodeAccessGate.Verify( "using System.Linq; " + source, runGenerator: runGenerator );
			Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
			Assert.AreEqual( 0, result.Denied.Count, $"Packages call the real OfType: {result}" );
		}
	}

	[TestMethod]
	[DataRow( false, false, DisplayName = "object[] Last" )]
	[DataRow( false, true, DisplayName = "object[] LastOrDefault" )]
	[DataRow( true, false, DisplayName = "List<object> Last" )]
	[DataRow( true, true, DisplayName = "List<object> LastOrDefault" )]
	public void SelectorNeverGetsAnElementTheTypeTestRejected( bool list, bool orDefault )
	{
		using var bound = new CancellationTokenSource( TimeSpan.FromMilliseconds( 400 ) );
		var confused = (int)probe.GetMethod( "Race" ).Invoke( null, [list, orDefault, bound.Token] );

		Assert.AreEqual( 0, confused, "OfType().Select() handed its selector an object that isn't the type OfType asked for" );
	}
}
