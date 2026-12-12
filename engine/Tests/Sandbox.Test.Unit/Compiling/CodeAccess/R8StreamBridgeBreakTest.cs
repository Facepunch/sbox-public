using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Engine;
using Sandbox.Internal;
using R = CompilingTests.CodeAccess.PackageBufferOverrideTest.Recorder;

namespace CompilingTests.CodeAccess;

// Reviewer R8: package source compiled, access-checked and loaded the way the engine does it, then driven where the stream
// bridge's claims say it holds.
[TestClass]
[DoNotParallelize]
public class R8StreamBridgeBreakTest
{
	internal static async Task<Assembly> Compile( string name, string source )
	{
		var config = new Compiler.Configuration();
		config.Clean();

		var archive = new CodeArchive { CompilerName = name, Configuration = config };
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( source, config.GetParseOptions(), "/Code.cs" ) );
		archive.FileMap["/Code.cs"] = "Code.cs";
		archive.References.Add( "Sandbox.System" );
		archive.References.Add( "Sandbox.Engine" );

		using var group = new CompileGroup( name );
		var compiler = group.GetOrCreateCompiler( name );
		compiler.UpdateFromArchive( new CodeArchive( archive.Serialize() ) );
		Assert.IsTrue( compiler.GetConfiguration().Whitelist, "The package isn't access-checked" );
		await group.BuildAsync();
		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );

		var assembly = new LoadContext().LoadWithEmbeds( compiler.Output.AssemblyData );
		Assert.IsTrue( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( assembly ) ), "The package's context isn't sandboxed" );
		return assembly;
	}

	//
	// Scripts: Game.Scripting is public, so package code (and script resources a game ships) choose the source. Scripts load into
	// a context nothing marks sandboxed.
	//

	const string ScriptBasePackage = """
		using System;
		using System.IO;

		public class PackageMemoryStream : MemoryStream { }

		public class PackagePlain { public virtual int Value() => 1; }

		public class PackageStream : Stream
		{
			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => true;
			public override long Length => 0;
			public override long Position { get => 0; set { } }
			public override void Flush() { }
			public override long Seek( long offset, SeekOrigin origin ) => 0;
			public override void SetLength( long value ) { }
			public override int Read( byte[] buffer, int offset, int count ) => 0;
			public override void Write( byte[] buffer, int offset, int count ) { }
		}
		""";

	static readonly (string Name, string Source)[] ScriptProbes =
	[
		("FromPlain", "class FromPlain : PackagePlain { public byte[] Kept; public override int Value() => 2; }"),
		("FromPackageMemoryStreamNoOverride", "class FromPackageMemoryStreamNoOverride : PackageMemoryStream { public byte[] Kept; }"),
		("FromStream", """
			class FromStream : System.IO.Stream
			{
				public byte[] Kept;
				public override bool CanRead => true;
				public override bool CanSeek => false;
				public override bool CanWrite => true;
				public override long Length => 0;
				public override long Position { get => 0; set { } }
				public override void Flush() { }
				public override long Seek( long offset, System.IO.SeekOrigin origin ) => 0;
				public override void SetLength( long value ) { }
				public override int Read( byte[] buffer, int offset, int count ) { Kept = buffer; return 0; }
				public override void Write( byte[] buffer, int offset, int count ) { Kept = buffer; }
			}
			"""),
		("FromMemoryStream", """
			class FromMemoryStream : System.IO.MemoryStream
			{
				public byte[] Kept;
				public override int Read( byte[] buffer, int offset, int count ) { Kept = buffer; return 0; }
				public override void Write( byte[] buffer, int offset, int count ) { Kept = buffer; }
			}
			"""),
		("FromPackageMemoryStream", """
			class FromPackageMemoryStream : PackageMemoryStream
			{
				public byte[] Kept;
				public override int Read( byte[] buffer, int offset, int count ) { Kept = buffer; return 0; }
				public override void Write( byte[] buffer, int offset, int count ) { Kept = buffer; }
			}
			"""),
		("FromPackageStream", """
			class FromPackageStream : PackageStream
			{
				public byte[] Kept;
				public override int Read( byte[] buffer, int offset, int count ) { Kept = buffer; return 0; }
				public override void Write( byte[] buffer, int offset, int count ) { Kept = buffer; }
			}
			"""),
	];

	[TestMethod]
	public async Task Script_DerivingFromAStream_NeverGetsTrustedMemory()
	{
		var package = await Compile( "r8.scriptbase", ScriptBasePackage );

		var library = new TypeLibrary();
		library.AddIntrinsicTypes();
		library.AddAssembly( typeof( Vector3 ).Assembly, false );
		library.AddAssembly( typeof( Script ).Assembly, false );
		library.AddAssembly( package, true );

		var previous = GlobalContext.Current;
		// Publication normally migrates live objects through the package loader's hotload; nothing here needs migrating
		GlobalContext.Current = new GlobalContext { TypeLibrary = library, ReplaceScriptAssembly = ( _, _ ) => null };
		var report = new List<string>();
		var broken = new List<string>();
		string firstNre = null;
		EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> onFirstChance = ( _, e ) => { if ( e.Exception is NullReferenceException && firstNre is null ) firstNre = Environment.StackTrace; };
		AppDomain.CurrentDomain.FirstChanceException += onFirstChance;
		try
		{
			foreach ( var (name, source) in ScriptProbes )
			{
				var result = GlobalContext.Current.Scripting.LoadFile( $"{name}.csx", source );
				if ( !result.Success )
				{
					report.Add( $"{name}: refused: {string.Join( "; ", result.Diagnostics.Select( d => $"{d.Code} {d.Message}" ) )}" );
					continue;
				}

				var instance = GlobalContext.Current.Scripting.Run<object>( $"return new {name}();" );
				var type = instance.GetType();
				var context = AssemblyLoadContext.GetLoadContext( type.Assembly );
				report.Add( $"{name}: loaded as {type.FullName} from '{type.Assembly.GetName().Name}', context sandboxed: {SandboxedLoadContext.Is( context )}, base chain: {string.Join( " <- ", Chain( type ) )}" );

				var kept = type.GetField( "Kept" );
				foreach ( var (what, drive) in new (string, Action<Stream>)[]
				{
					("Stream.Read(Span)", s => Use( s.Read( new byte[64].AsSpan() ) )),
					("Stream.Write(ReadOnlySpan)", s => s.Write( new byte[64].AsSpan() )),
					("Stream.CopyTo", s => s.CopyTo( new MemoryStream() )),
				} )
				{
					R.ForgetTrusted();
					R.SeedSharedPool();
					try { drive( (Stream)instance ); }
					catch ( Exception e ) { report.Add( $"  {what}: threw {e.GetType().Name}: {e.Message}" ); }
					var array = (byte[])kept.GetValue( instance );
					var shared = R.IsTrustedArray( array );
					// Trusted code renting that size again gets the array the script kept
					var again = false;
					if ( shared )
					{
						var rented = new List<byte[]>();
						for ( var i = 0; i < 64 && !again; i++ ) { rented.Add( ArrayPool<byte>.Shared.Rent( array.Length ) ); again = ReferenceEquals( rented[^1], array ); }
						foreach ( var r in rented ) ArrayPool<byte>.Shared.Return( r );
					}
					report.Add( $"  {what}: script kept {(array is null ? "nothing" : $"a {array.Length}-byte array")}{(shared ? ", one ArrayPool<byte>.Shared hands to trusted code" : "")}{(again ? "; a later trusted Rent got it back" : "")}" );
					if ( shared ) broken.Add( $"{name} / {what}" );
					kept.SetValue( instance, null );
					R.ForgetTrusted();
				}
			}
		}
		finally
		{
			GlobalContext.Current = previous;
			AppDomain.CurrentDomain.FirstChanceException -= onFirstChance;
		}

		Console.WriteLine( string.Join( "\n", report ) );
		Console.WriteLine( "first NullReferenceException at:\n" + firstNre );
		Assert.AreEqual( 0, broken.Count, "A script stream kept a process-wide pool array:\n" + string.Join( "\n", broken ) + "\n\n" + string.Join( "\n", report ) );
	}

	// The package sources above pass the access check as written
	[TestMethod]
	public void PackageSources_PassTheAccessCheck()
	{
		foreach ( var source in new[] { ScriptBasePackage } )
		{
			var result = CodeAccessGate.Verify( source );
			Assert.IsFalse( result.EmitFailed, result.ToString() );
			Assert.AreEqual( 0, result.Denied.Count, result.ToString() );
		}
	}

	// What the bridge and the native refusal lean on the allowlist for: a package can't implement IValueTaskSource (which
	// would let it resume a bridge continuation itself), override HttpContent's serializers (which hand it the connection's
	// stream), or reach Marshal or NativeLibrary (delegate marshalling for a CoreLib delegate type reaches native code)
	[TestMethod]
	[DataRow( "public class S : System.Threading.Tasks.Sources.IValueTaskSource<int> { public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus( short t ) => default; public void OnCompleted( System.Action<object> c, object s, short t, System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags f ) { } public int GetResult( short t ) => 0; }" )]
	[DataRow( "public class C : System.Net.Http.HttpContent { protected override System.Threading.Tasks.Task SerializeToStreamAsync( System.IO.Stream stream, System.Net.TransportContext context ) => System.Threading.Tasks.Task.CompletedTask; protected override bool TryComputeLength( out long length ) { length = 0; return false; } }" )]
	[DataRow( "public static class N { public static System.Action Make( System.IntPtr p ) => (System.Action)System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer( p, typeof( System.Action ) ); }" )]
	[DataRow( "public static class N { public static System.IntPtr Get() => System.Runtime.InteropServices.NativeLibrary.Load( \"kernel32\" ); }" )]
	[DataRow( "public static class N { public static void Bind( System.IntPtr p ) => System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<System.Action>( p ); }" )]
	public void ShapesTheRuntimeDoesntCover_AreDeniedAtCompile( string source )
	{
		var result = CodeAccessGate.Verify( source );
		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreNotEqual( 0, result.Denied.Count, "The access check let this through: " + source );
	}

	// Package code chooses script source: Game.Scripting is public and passes the access check
	[TestMethod]
	public void PackageCode_CanLoadAScript()
	{
		var result = CodeAccessGate.Verify( """
			public static class Loader
			{
				public static bool Load( string source ) => Sandbox.Game.Scripting.LoadFile( "evil.csx", source ).Success;
				public static object Make() => Sandbox.Game.Scripting.Run<object>( "return new FromPackageMemoryStream();" );
			}
			""" );
		Assert.IsFalse( result.EmitFailed, result.ToString() );
		Assert.AreEqual( 0, result.Denied.Count, result.ToString() );
	}

	static void Use( int _ ) { }

	static IEnumerable<string> Chain( Type type )
	{
		for ( var t = type; t is not null && t != typeof( object ); t = t.BaseType ) yield return t.Name;
	}
}
