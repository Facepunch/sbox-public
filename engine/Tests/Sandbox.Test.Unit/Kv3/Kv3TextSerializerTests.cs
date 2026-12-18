using System;
using System.IO;

namespace Kv3Tests;

[TestClass]
public class Kv3TextSerializerTests
{
	private const string EncodingGuid = "e21c7f3c-8a33-41c5-9977-a76d3a32aa0d";
	private const string ModelDoc29Guid = "3cec427c-1b0e-4d48-a90a-0436f33a6041";

	[TestMethod]
	public void ParsesRepresentativeModeldoc29Document()
	{
		const string text = """
		<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc29:version{3cec427c-1b0e-4d48-a90a-0436f33a6041} -->
		{
			rootNode =
			{
				_class = "RootNode"
				children = [ ]
				model_archetype = ""
			}
		}
		""";

		var document = Kv3TextSerializer.Parse( text );

		Assert.AreEqual( "text", document.Header.EncodingName );
		Assert.AreEqual( EncodingGuid, document.Header.EncodingVersion );
		Assert.AreEqual( "modeldoc29", document.Header.FormatName );
		Assert.AreEqual( ModelDoc29Guid, document.Header.FormatVersion );

		var root = AssertObject( document.Root );
		var rootNode = AssertObject( GetMember( root, "rootNode" ).Value );
		var classValue = AssertString( GetMember( rootNode, "_class" ).Value );
		Assert.AreEqual( "RootNode", classValue.Value );
	}

	[TestMethod]
	public void PreservesUnknownKeysClassesAndMemberOrder()
	{
		const string source = """
		<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc29:version{3cec427c-1b0e-4d48-a90a-0436f33a6041} -->
		{
			rootNode =
			{
				_class = "SomeUnknownNode"
				unknown_integer = 12
				"dmg.bullets" = -1.0
				unknown_resource = resource:"models/dev/unknown.vmdl"
			}
		}
		""";

		var parsed = Kv3TextSerializer.Parse( source );
		var written = Kv3TextSerializer.Write( parsed );
		var reparsed = Kv3TextSerializer.Parse( written );

		var root = AssertObject( reparsed.Root );
		var rootNode = AssertObject( GetMember( root, "rootNode" ).Value );
		var actualOrder = rootNode.Members.Select( x => x.Name ).ToArray();
		CollectionAssert.AreEqual( new[] { "_class", "unknown_integer", "dmg.bullets", "unknown_resource" }, actualOrder );

		var classValue = AssertString( GetMember( rootNode, "_class" ).Value );
		Assert.AreEqual( "SomeUnknownNode", classValue.Value );

		var unknownResource = GetMember( rootNode, "unknown_resource" ).Value;
		var typedResource = AssertTyped( unknownResource );
		Assert.AreEqual( "resource", typedResource.TypeName );
		Assert.AreEqual( "models/dev/unknown.vmdl", AssertString( typedResource.Value ).Value );
	}

	[TestMethod]
	public void ParsesAndWritesStandaloneValues()
	{
		var value = Kv3TextSerializer.ParseValue( """
			[
				{
					name = "body"
					weight = 0.75
				},
			]
			""" );

		var written = Kv3TextSerializer.WriteValue( value );
		var reparsed = Kv3TextSerializer.ParseValue( written );

		Assert.IsTrue( value.SemanticEquals( reparsed ) );
	}

	[TestMethod]
	public void ParsesAllSupportedValueKinds()
	{
		const string text = """
		<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->
		{
			null_value = null
			bool_value = true
			signed_value = -42
			unsigned_value = 9223372036854775808
			float_value = 0.25
			positive_infinity = inf
			negative_infinity = -inf
			not_a_number = nan
			string_value = "line1\nline2\?"
			typed_value = resource|resource:"materials/dev/grid.vmat"
			array_value = [ null, false, -1, 9223372036854775808, 3.0, "x", resource:"models/a.vmdl", ]
			object_value = { nested = 1 }
		}
		""";

		var document = Kv3TextSerializer.Parse( text );
		var root = AssertObject( document.Root );

		Assert.IsInstanceOfType( GetMember( root, "null_value" ).Value, typeof( Kv3NullValue ) );
		Assert.IsInstanceOfType( GetMember( root, "bool_value" ).Value, typeof( Kv3BooleanValue ) );
		Assert.IsInstanceOfType( GetMember( root, "signed_value" ).Value, typeof( Kv3IntValue ) );
		Assert.IsInstanceOfType( GetMember( root, "unsigned_value" ).Value, typeof( Kv3UIntValue ) );
		Assert.IsInstanceOfType( GetMember( root, "float_value" ).Value, typeof( Kv3DoubleValue ) );
		Assert.IsInstanceOfType( GetMember( root, "string_value" ).Value, typeof( Kv3StringValue ) );
		Assert.IsInstanceOfType( GetMember( root, "typed_value" ).Value, typeof( Kv3TypedValue ) );
		Assert.IsInstanceOfType( GetMember( root, "array_value" ).Value, typeof( Kv3ArrayValue ) );
		Assert.IsInstanceOfType( GetMember( root, "object_value" ).Value, typeof( Kv3ObjectValue ) );

		Assert.AreEqual( 9223372036854775808UL, ((Kv3UIntValue)GetMember( root, "unsigned_value" ).Value).Value );
		Assert.IsTrue( double.IsPositiveInfinity( ((Kv3DoubleValue)GetMember( root, "positive_infinity" ).Value).Value ) );
		Assert.IsTrue( double.IsNegativeInfinity( ((Kv3DoubleValue)GetMember( root, "negative_infinity" ).Value).Value ) );
		Assert.IsTrue( double.IsNaN( ((Kv3DoubleValue)GetMember( root, "not_a_number" ).Value).Value ) );

		var stringValue = AssertString( GetMember( root, "string_value" ).Value );
		Assert.AreEqual( "line1\nline2?", stringValue.Value );

		var typedValue = AssertTyped( GetMember( root, "typed_value" ).Value );
		CollectionAssert.AreEqual( new[] { "resource" }, typedValue.Flags );

		var written = Kv3TextSerializer.Write( document );
		Assert.IsFalse( written.Contains( "9223372036854775808u", StringComparison.Ordinal ) );
		StringAssert.Contains( written, "resource|resource:" );
		Assert.IsTrue( document.SemanticEquals( Kv3TextSerializer.Parse( written ) ) );
	}

	[TestMethod]
	public void ReportsLineAndColumnForUnsupportedSyntax()
	{
		const string text = """
		<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc29:version{3cec427c-1b0e-4d48-a90a-0436f33a6041} -->
		{
			value = nope
		}
		""";

		var exception = Assert.ThrowsException<Kv3ParseException>( () => Kv3TextSerializer.Parse( text ) );

		Assert.AreEqual( 3, exception.Line );
		Assert.IsTrue( exception.Column > 1 );
		StringAssert.Contains( exception.Message, "Unsupported bare identifier value 'nope'" );
	}

	[TestMethod]
	public void ParsesLineBlockAndHtmlComments()
	{
		const string text = """
		<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc29:version{3cec427c-1b0e-4d48-a90a-0436f33a6041} -->
		{
			// line comment
			value = 10
			/* block comment */
			typed = resource:"materials/dev/test.vmat"
			<!-- html comment -->
		}
		""";

		var root = AssertObject( Kv3TextSerializer.Parse( text ).Root );

		Assert.AreEqual( 2, root.Members.Count );
		Assert.AreEqual( 10L, ((Kv3IntValue)GetMember( root, "value" ).Value).Value );
		Assert.AreEqual( "resource", AssertTyped( GetMember( root, "typed" ).Value ).TypeName );
	}

	[TestMethod]
	public void ParseWriteParseRetainsSemanticsAndWriterIsIdempotent()
	{
		const string text = """"
		<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->
		{
			rootNode =
			{
				_class = "RootNode"
				children =
				[
					{
						_class = "BreakCommand"
						game_keys =
						{
							name = resource:"particles/break/break.cardboard.vpcf"
							note = """
		Imported from VMDL
		==Warnings==
		Physics data pending: \"""embedded triple quotes.
		"""
						}
					},
				]
			}
		}
		"""";

		var firstParse = Kv3TextSerializer.Parse( text.ReplaceLineEndings( "\r\n" ) );
		var root = AssertObject( firstParse.Root );
		var rootNode = AssertObject( GetMember( root, "rootNode" ).Value );
		var child = AssertObject( ((Kv3ArrayValue)GetMember( rootNode, "children" ).Value).Values[0] );
		var gameKeys = AssertObject( GetMember( child, "game_keys" ).Value );
		var note = AssertString( GetMember( gameKeys, "note" ).Value );
		Assert.AreEqual( "Imported from VMDL\n==Warnings==\nPhysics data pending: \"\"\"embedded triple quotes.", note.Value );

		var firstWrite = Kv3TextSerializer.Write( firstParse );
		var secondParse = Kv3TextSerializer.Parse( firstWrite );
		var secondWrite = Kv3TextSerializer.Write( secondParse );

		Assert.IsTrue( firstParse.SemanticEquals( secondParse ) );
		Assert.AreEqual( firstWrite, secondWrite );
	}

	[TestMethod]
	public void RoundTripsShippedModelDocuments()
	{
		var repositoryRoot = FindRepositoryRoot();
		var gamePath = Path.Combine( repositoryRoot, "game" );
		var files = Directory.EnumerateFiles( gamePath, "*.vmdl", SearchOption.AllDirectories )
			.Order()
			.ToArray();

		Assert.IsTrue( files.Length > 0, $"No shipped .vmdl files found under '{gamePath}'." );

		foreach ( var (file, source) in ShippedFiles.Read( files, File.ReadAllText ) )
		{
			var relativePath = Path.GetRelativePath( repositoryRoot, file );
			var firstParse = ParseWithPath( source, relativePath );
			var firstWrite = Kv3TextSerializer.Write( firstParse );
			var secondParse = ParseWithPath( firstWrite, relativePath );
			var secondWrite = Kv3TextSerializer.Write( secondParse );

			Assert.IsTrue( firstParse.SemanticEquals( secondParse ), $"{relativePath} changed semantically after writing." );
			Assert.AreEqual( firstWrite, secondWrite, $"{relativePath} was not stable after a second write." );
		}
	}

	private static Kv3Member GetMember( Kv3ObjectValue value, string name )
	{
		var member = value.Members.FirstOrDefault( x => x.Name == name );
		Assert.IsNotNull( member, $"Expected member '{name}'." );
		return member;
	}

	private static Kv3ObjectValue AssertObject( Kv3Value value )
	{
		Assert.IsInstanceOfType( value, typeof( Kv3ObjectValue ) );
		return (Kv3ObjectValue)value;
	}

	private static Kv3StringValue AssertString( Kv3Value value )
	{
		Assert.IsInstanceOfType( value, typeof( Kv3StringValue ) );
		return (Kv3StringValue)value;
	}

	private static Kv3TypedValue AssertTyped( Kv3Value value )
	{
		Assert.IsInstanceOfType( value, typeof( Kv3TypedValue ) );
		return (Kv3TypedValue)value;
	}

	private static Kv3Document ParseWithPath( string source, string path )
	{
		try
		{
			return Kv3TextSerializer.Parse( source );
		}
		catch ( Kv3ParseException exception )
		{
			Assert.Fail( $"{path}: {exception.Message}" );
			throw;
		}
	}

	private static string FindRepositoryRoot()
	{
		var searchPaths = new[]
		{
			Directory.GetCurrentDirectory(),
			AppContext.BaseDirectory
		};

		foreach ( var searchPath in searchPaths )
		{
			for ( var directory = new DirectoryInfo( searchPath ); directory is not null; directory = directory.Parent )
			{
				if ( Directory.Exists( Path.Combine( directory.FullName, "game" ) ) &&
					Directory.Exists( Path.Combine( directory.FullName, "engine", "Sandbox.Tools" ) ) )
				{
					return directory.FullName;
				}
			}
		}

		Assert.Fail( "Could not locate the repository root for shipped ModelDoc round-trip coverage." );
		throw new InvalidOperationException();
	}
}
