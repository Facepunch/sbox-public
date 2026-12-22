using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Engine;
using Sandbox.Internal;

namespace CompilingTests.CodeAccess;

// Scripts load into a context the runtime doesn't treat as sandboxed and aren't compiled by the access check, so the
// script resolver only offers a script base classes compiled code may derive from, and none with a Rules.NoOverride slot
// a script could declare (TypeLibraryScriptResolver.IsDerivable). These load scripts against package bases, loaded the
// way the engine loads a package, and against engine-side bases the runtime has no sandboxed class to go by.
[TestClass]
[DoNotParallelize]
public class ScriptInheritanceRulesTest
{
	// Bases a package may declare: none of them overrides a member the rules protect
	const string PackageBases = """
		using System;
		using System.IO;
		using System.Text;

		public class PackageReader : TextReader { public override int Read() => -1; }
		public class PackageWriter : TextWriter { public override Encoding Encoding => Encoding.UTF8; }
		public class PackageBinaryWriter : BinaryWriter { public PackageBinaryWriter() : base( Stream.Null ) { } }
		public class PackageMemoryStream : MemoryStream { }
		public class PackageRandom : Random { }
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

	// Engine-side bases: trusted code, which may derive from what packages can't
	const string TrustedBases = """
		public class TrustedEncoding : System.Text.UTF8Encoding { }
		public class TrustedMemoryStream : System.IO.MemoryStream { }
		""";

	static Assembly CompileTrusted( string source )
	{
		var compilation = CSharpCompilation.Create( "script.trusted.bases", [CSharpSyntaxTree.ParseText( source )], CodeAccessGate.BuildReferences(),
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );
		using var stream = new MemoryStream();
		var emitted = compilation.Emit( stream );
		Assert.IsTrue( emitted.Success, string.Join( "\n", emitted.Diagnostics ) );
		stream.Position = 0;
		return new AssemblyLoadContext( "script.trusted.bases", true ).LoadFromStream( stream );
	}

	static Assembly package;
	static Assembly trusted;

	static async Task<(bool Loaded, string Diagnostics)> LoadScript( string name, string source )
	{
		package ??= await R8StreamBridgeBreakTest.Compile( "scriptrules.bases", PackageBases );
		trusted ??= CompileTrusted( TrustedBases );

		var library = new TypeLibrary();
		library.AddIntrinsicTypes();
		library.AddAssembly( typeof( Vector3 ).Assembly, false );
		library.AddAssembly( typeof( Script ).Assembly, false );
		library.AddAssembly( package, true );
		library.AddAssembly( trusted, true );

		var previous = GlobalContext.Current;
		GlobalContext.Current = new GlobalContext { TypeLibrary = library, ReplaceScriptAssembly = ( _, _ ) => null };
		try
		{
			var result = GlobalContext.Current.Scripting.LoadFile( $"{name}.csx", source );
			return (result.Success, string.Join( "; ", result.Diagnostics.Select( d => $"{d.Code} {d.Message}" ) ));
		}
		finally
		{
			GlobalContext.Current = previous;
		}
	}

	// What Breen reports for a base the resolver doesn't offer: it gets none of the base's members, its constructors included
	const string NotOffered = "SCR_TYPE The host has not approved a parameterless base constructor";

	// What Breen reports for a member whose signature names a type scripts don't have
	const string SpanUnavailable = "SCR_DEPENDENCY 'R' requires unavailable type 'System.Span<byte>'";

	static async Task AssertRefused( string name, string source, string why )
	{
		var (loaded, diagnostics) = await LoadScript( name, source );
		Assert.IsFalse( loaded, $"{name} loaded: {diagnostics}" );
		StringAssert.Contains( diagnostics, why, $"{name} was refused for another reason" );
	}

	static async Task AssertLoads( string name, string source )
	{
		var (loaded, diagnostics) = await LoadScript( name, source );
		Assert.IsTrue( loaded, $"{name} was refused: {diagnostics}" );
	}

	// A base with a guarded slot isn't offered at all, whether or not the script overrides that slot
	[TestMethod]
	[DataRow( "class S : TrustedMemoryStream { public override int Read( byte[] buffer, int offset, int count ) => 0; }", DisplayName = "Engine MemoryStream, Read override" )]
	[DataRow( "class S : PackageMemoryStream { public override int Read( byte[] buffer, int offset, int count ) => 0; }", DisplayName = "Package MemoryStream, Read override" )]
	[DataRow( "class S : PackageMemoryStream { }", DisplayName = "Package MemoryStream, no override" )]
	[DataRow( "class R : PackageReader { public override int Read( char[] buffer, int index, int count ) => 0; }", DisplayName = "Package TextReader, array Read override" )]
	[DataRow( "class R : PackageReader { public override int Read() => 1; }", DisplayName = "Package TextReader, single Read override" )]
	[DataRow( "class W : PackageWriter { public override void Write( char[] buffer ) { } }", DisplayName = "Package TextWriter, array Write override" )]
	[DataRow( "class B : PackageBinaryWriter { public override void Write( byte[] buffer, int index, int count ) { } }", DisplayName = "Package BinaryWriter, array Write override" )]
	public Task GuardedSlotBase_IsRefused( string source ) => AssertRefused( "Guarded", source, NotOffered );

	// Random is offered, but not its NextBytes( Span<byte> ) slot, which the framework calls with uninitialised stack or a
	// pooled array (RandomNextBytesRuleTest). A script can't name Span<byte>, so it can't declare the override, and a base
	// with the slot is offered only because no script can (TypeLibraryScriptResolver.IsDerivable).
	[TestMethod]
	[DataRow( "class R : PackageRandom { public override void NextBytes( System.Span<byte> buffer ) { } }", DisplayName = "Package Random" )]
	[DataRow( "class R : System.Random { public override void NextBytes( System.Span<byte> buffer ) { } }", DisplayName = "Random" )]
	public Task RandomNextBytesSpanOverride_IsRefused( string source ) => AssertRefused( "RandomNextBytes", source, SpanUnavailable );

	// A framework class that isn't on the package compiler's derivable list, reached through an engine-side base
	[TestMethod]
	public Task UnreviewedFrameworkBase_IsRefused() => AssertRefused( "FromEncoding", "class FromEncoding : TrustedEncoding { }", NotOffered );

	// What packages may derive from without a guarded slot a script could declare stays open to scripts. A package class
	// deriving from Stream itself has the runtime's bridge as its parent, whose buffer slots are sealed, so its own
	// overrides are slots of its own that a script may override too, as packages may.
	[TestMethod]
	public async Task ReviewedBases_Load()
	{
		await AssertLoads( "FromRandom", "class FromRandom : PackageRandom { public override int Next() => 4; }" );
		await AssertLoads( "FromFrameworkRandom", "class FromFrameworkRandom : System.Random { public override int Next() => 4; public override void NextBytes( byte[] buffer ) { } }" );
		await AssertLoads( "FromStream", "class FromStream : PackageStream { public override int Read( byte[] buffer, int offset, int count ) => 1; }" );
	}

	// The resolver's own view of the same bases
	[TestMethod]
	public async Task Derivable_MatchesWhatScriptsAreOffered()
	{
		package ??= await R8StreamBridgeBreakTest.Compile( "scriptrules.bases", PackageBases );
		trusted ??= CompileTrusted( TrustedBases );

		Assert.IsTrue( TypeLibraryScriptResolver.IsDerivable( package.GetType( "PackageRandom", true ) ) );
		Assert.IsFalse( TypeLibraryScriptResolver.IsDerivable( package.GetType( "PackageMemoryStream", true ) ) );
		Assert.IsFalse( TypeLibraryScriptResolver.IsDerivable( package.GetType( "PackageReader", true ) ) );
		Assert.IsFalse( TypeLibraryScriptResolver.IsDerivable( trusted.GetType( "TrustedEncoding", true ) ) );
		Assert.IsTrue( TypeLibraryScriptResolver.IsDerivable( package.GetType( "PackageStream", true ) ), "bridged package stream" );
	}

	// The runtime, without the resolver: a class from a context nobody marked, deriving from package code, can't put its own
	// code in a guarded stream slot either. A package class deriving from Stream itself has its slots bridged, so a class
	// deriving from it still overrides them.
	[TestMethod]
	public async Task UnmarkedClass_DerivingFromAPackageStream_IsRefusedAtLoad()
	{
		var bases = await R8StreamBridgeBreakTest.Compile( "scriptrules.runtimebases", """
			public class PackageMemoryStream : System.IO.MemoryStream { }
			public class PackageStream : System.IO.Stream
			{
				public override bool CanRead => true;
				public override bool CanSeek => false;
				public override bool CanWrite => true;
				public override long Length => 0;
				public override long Position { get => 0; set { } }
				public override void Flush() { }
				public override long Seek( long offset, System.IO.SeekOrigin origin ) => 0;
				public override void SetLength( long value ) { }
				public override int Read( byte[] buffer, int offset, int count ) => 0;
				public override void Write( byte[] buffer, int offset, int count ) { }
			}
			""" );

		var derived = CompileUnmarked( bases, """
			public class Overrides : PackageMemoryStream { public override int Read( byte[] buffer, int offset, int count ) => 0; }
			public class Plain : PackageMemoryStream { }
			public class Bridged : PackageStream { public override int Read( byte[] buffer, int offset, int count ) => 0; }
			""" );
		Assert.IsFalse( SandboxedLoadContext.Is( AssemblyLoadContext.GetLoadContext( derived ) ) );

		var refused = Assert.ThrowsException<TypeLoadException>( () => derived.GetType( "Overrides", true ) );
		StringAssert.Contains( refused.Message, "System.IO.Stream.Read" );
		Assert.IsNotNull( Activator.CreateInstance( derived.GetType( "Plain", true ) ) );
		Assert.IsNotNull( Activator.CreateInstance( derived.GetType( "Bridged", true ) ) );
	}

	static unsafe Assembly CompileUnmarked( Assembly reference, string source )
	{
		Assert.IsTrue( reference.TryGetRawMetadata( out var blob, out var length ) );
		using var module = ModuleMetadata.CreateFromMetadata( (IntPtr)blob, length );
		using var assemblyMetadata = Microsoft.CodeAnalysis.AssemblyMetadata.Create( module );
		var metadata = assemblyMetadata.GetReference();
		var compilation = CSharpCompilation.Create( "unmarked.derived", [CSharpSyntaxTree.ParseText( source )], [.. CodeAccessGate.BuildReferences(), metadata],
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );
		using var stream = new MemoryStream();
		var emitted = compilation.Emit( stream );
		Assert.IsTrue( emitted.Success, string.Join( "\n", emitted.Diagnostics ) );
		stream.Position = 0;
		var context = new AssemblyLoadContext( "unmarked.derived", true );
		context.Resolving += ( _, name ) => name.Name == reference.GetName().Name ? reference : null;
		return context.LoadFromStream( stream );
	}

	// The resolver reads the package compiler's rule data: each entry has to be how MemberSignature spells a framework member
	[TestMethod]
	public void RuleEntries_NameFrameworkMembers()
	{
		var framework = new[] { typeof( Stream ), typeof( MemoryStream ), typeof( TextReader ), typeof( TextWriter ), typeof( BinaryWriter ), typeof( Random ) };
		var computed = framework.SelectMany( t => t.GetMethods( BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly ) )
			.Where( m => m.IsVirtual )
			.Select( MemberSignature.Method )
			.ToHashSet();
		var missing = Rules.NoOverride.Where( entry => !computed.Contains( entry ) ).ToArray();
		Assert.AreEqual( 0, missing.Length, "No framework virtual has these signatures:\n" + string.Join( "\n", missing ) );

		_ = typeof( System.Text.Json.JsonSerializer );
		var types = AppDomain.CurrentDomain.GetAssemblies().Where( a => !a.IsDynamic )
			.SelectMany( a => { try { return a.GetExportedTypes(); } catch { return []; } } )
			.Select( MemberSignature.Type ).ToHashSet();
		missing = Rules.DerivableFrameworkTypes.Concat( Rules.DerivableFrameworkFamilies ).Where( entry => !types.Contains( entry ) ).ToArray();
		Assert.AreEqual( 0, missing.Length, "No loaded type has these names:\n" + string.Join( "\n", missing ) );
	}
}
