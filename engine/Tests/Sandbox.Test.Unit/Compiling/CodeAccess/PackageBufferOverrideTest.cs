using System;
using System.IO;
using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox;

namespace CompilingTests.CodeAccess;

// Package text writers and streams, compiled and loaded the way a package is, then driven through
// the framework paths that hand their overrides a buffer.
[TestClass]
[DoNotParallelize]
public class PackageBufferOverrideTest
{
	static async Task<Assembly> Compile( string name, string source )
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
		await group.BuildAsync();

		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );
		return Assembly.Load( compiler.Output.AssemblyData );
	}

	[TestMethod]
	public async Task TextWriter_OverridingWriteString_GetsEveryWrite()
	{
		var assembly = await Compile( "buffer.writer", """
			public class Shouting : System.IO.TextWriter
			{
				public string Text = "";
				public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
				public override void Write( char value ) => Text += char.ToUpperInvariant( value );
				public override void Write( string value ) => Text += value.ToUpperInvariant();
			}
			""" );

		var type = assembly.GetType( "Shouting" );
		var writer = (TextWriter)Activator.CreateInstance( type );
		writer.NewLine = "|";

		writer.Write( "string " );
		writer.Write( "span ".AsSpan() );
		writer.WriteLine( "line".AsSpan() );
		writer.Write( "array ".ToCharArray(), 0, 6 );
		writer.Write( 12 );
		await writer.WriteAsync( " memory".AsMemory() );
		await writer.WriteLineAsync( " async".ToCharArray(), 0, 6 );

		Assert.AreEqual( "STRING SPAN LINE|ARRAY 12 MEMORY ASYNC|", type.GetField( "Text" ).GetValue( writer ) );
	}
}
