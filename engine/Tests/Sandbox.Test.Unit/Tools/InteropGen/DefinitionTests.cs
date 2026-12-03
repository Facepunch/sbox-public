using Facepunch.InteropGen;
using Facepunch.InteropGen.Parsers;

namespace Sandbox.Test.Tools.InteropGen;

/// <summary>
/// Exercises declaration diagnostics and inheritance through the definition parser.
/// </summary>
[TestClass]
public class DefinitionTests
{
	private static Definition Parse( string text )
	{
		var definition = new Definition();
		new GlobalParser( new InteropPipeline() ).Parse( definition, text, "test.def" );
		TypeResolver.Resolve( definition );
		return definition;
	}

	/// <summary>
	/// Concurrent roots and both import policies share the same canonical dependency.
	/// </summary>
	[TestMethod]
	public void ManifestSharesResolvedDefinitions()
	{
		var dir = System.IO.Directory.CreateTempSubdirectory();
		try
		{
			string child = System.IO.Path.Combine( dir.FullName, "child.def" );
			string root = System.IO.Path.Combine( dir.FullName, "root.def" );
			System.IO.File.WriteAllText( child, "native struct Value;" );
			System.IO.File.WriteAllText( root, "inherit child.def\nskipall ./child.def" );

			var pipeline = new InteropPipeline();
			Parallel.Invoke( () => pipeline.Build( child ), () => pipeline.Build( root ) );
			var definition = pipeline.Build( root );
			Assert.AreSame( pipeline.Build( child ), definition.IncludedDefinitions.Single() );
			Assert.AreSame( definition.SkipAll.Single(), definition.IncludedDefinitions.Single() );
		}
		finally
		{
			dir.Delete( true );
		}
	}

	/// <summary>
	/// Moving an export into an inherited binding changes the child's table even when its file stays the same.
	/// </summary>
	[TestMethod]
	public void InheritedExportChangesChildHash()
	{
		var directory = System.IO.Directory.CreateTempSubdirectory();
		try
		{
			var parent = System.IO.Path.Combine( directory.FullName, "parent.def" );
			var child = System.IO.Path.Combine( directory.FullName, "child.def" );
			const string shared = "native class Example\n{\nvoid Run();\n}";
			System.IO.File.WriteAllText( child, $"inherit parent.def\n{shared}" );
			System.IO.File.WriteAllText( parent, "" );
			var original = new InteropPipeline().Build( child );

			System.IO.File.WriteAllText( parent, shared );
			var moved = new InteropPipeline().Build( child );

			Assert.AreEqual( original.FullText, moved.FullText );
			Assert.AreEqual( 2, NativeExportTable.Slots( original, new SkipPolicy( original ) ).Count() );
			Assert.AreEqual( 1, NativeExportTable.Slots( moved, new SkipPolicy( moved ) ).Count() );
			Assert.AreNotEqual( original.Hash, moved.Hash );
		}
		finally
		{
			directory.Delete( true );
		}
	}

	/// <summary>
	/// A leaf inherits each ancestor's declared instance methods in either declaration order.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void InheritsCompleteHierarchy( bool leafFirst )
	{
		string[] classes = ["native class Root\n{\nvoid Action();\nstatic void Create();\n}",
			"native class Middle : Root\n{\nvoid Update();\n}", "native class Leaf : Middle\n{\n}"];

		var definition = Parse( string.Join( "\n", leafFirst ? classes.Reverse() : classes ) );
		var leaf = definition.Classes.Single( c => c.ManagedName == "Leaf" );
		CollectionAssert.AreEqual( new[] { "Update", "Action" }, leaf.Functions.Select( f => f.Name ).ToArray() );
		Assert.AreEqual( "Root", leaf.Functions[1].Class.ManagedName );
	}

	/// <summary>
	/// Ineffective modifiers and malformed signatures identify the physical source line.
	/// </summary>
	[TestMethod]
	[DataRow( "int Value() const;" )]
	[DataRow( "void Set( bogus int value );" )]
	[DataRow( "void Set( ref out int value );" )]
	[DataRow( "void Set( out out string value );" )]
	[DataRow( "void MissingSemicolon()" )]
	public void ReportsDeclarationLocation( string signature )
	{
		var error = Assert.ThrowsException<System.IO.InvalidDataException>( () => Parse( $"native class Test\n{{\n\n{signature}\n}}" ) );
		StringAssert.Contains( error.Message, "test.def(4)" );
	}

	/// <summary>
	/// Enum modifiers cannot disappear when a user-defined type is resolved.
	/// </summary>
	[TestMethod]
	public void ReportsEnumCastAtDeclaration()
	{
		var error = Assert.ThrowsException<System.FormatException>( () => Parse( "native enum Flag;\nnative class Test\n{\nCastTo[int] Flag Get();\n}" ) );
		StringAssert.Contains( error.Message, "test.def(4)" );
	}

	/// <summary>
	/// An extra modifier on an owned string output reports the declaration that selected it.
	/// </summary>
	[TestMethod]
	[DataRow( "cref out" )]
	[DataRow( "out cast" )]
	public void RejectsMixedOutStringModifiers( string modifiers )
	{
		var error = Assert.ThrowsException<System.FormatException>( () => Parse( $"native class Test\n{{\nvoid Set( {modifiers} string value );\n}}" ) );
		StringAssert.Contains( error.Message, "test.def(3)" );
		StringAssert.Contains( error.Message, "out string value" );
	}

	/// <summary>
	/// Raw string contents survive parsing and emission, including lines which resemble DSL comments.
	/// </summary>
	[TestMethod]
	public void EmitsRawStringsVerbatim()
	{
		const string body = """
			if ( this->enabled ) return R"(a " } z)";
			return R"tag(a " }

			// this->literal (  ) )" }
			// )tag";
			""";
		var definition = Parse( $"native class Test\n{{\ninline string Get()\n{{\n{body}\n}}\nvoid Next();\n}}" );
		Assert.AreEqual( "Next", definition.Classes.Single().Functions[1].Name );
		new Mangler().Mangle( definition.Classes );
		var writer = new NativeWriter( definition, "test.cpp" );
		writer.Generate();
		StringAssert.Contains( writer.ToString().ReplaceLineEndings(), body.Replace( "this->enabled", "self->enabled" ).ReplaceLineEndings() );
	}

	/// <summary>
	/// A native bool bit-field is read by value before the thunk converts it to an ABI integer.
	/// </summary>
	[TestMethod]
	public void ReadsInlineBitFieldByValue()
	{
		var definition = Parse( "native class Test\n{\ninline bool Enabled()\n{\nreturn self->flag;\n}\n}" );
		new Mangler().Mangle( definition.Classes );
		var writer = new NativeWriter( definition, "test.cpp" );
		writer.Generate();
		StringAssert.Contains( writer.ToString(), "[&]() -> bool" );
		StringAssert.Contains( writer.ToString(), "return __result ? 1 : 0;" );
	}

	/// <summary>
	/// Braces in a C++ expression, a comment or a string leave the following declaration intact.
	/// </summary>
	[TestMethod]
	public void ReadsInlineBodyBeforeNextMember()
	{
		var definition = Parse( """
			native class Test
			{
				inline string Get( bool early )
				{
					if ( early ) {
						return "}"; /* } */
					}
					CBufferString value;
					return value;
				}
				void Next();
			}
			""" );
		var methods = definition.Classes.Single().Functions;
		Assert.AreEqual( 2, methods.Count );
		StringAssert.Contains( methods[0].Body.ToString(), "return value;" );
		Assert.AreEqual( "Next", methods[1].Name );
	}
}
