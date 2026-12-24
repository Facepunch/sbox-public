using System.Collections.Generic;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using AssemblyMetadata = Sandbox.AssemblyMetadata;

namespace Mounting;

/// <summary>
/// <see cref="AssemblyMetadata.GetMetadataValues"/>, which reads a mount assembly's ident before it loads.
/// </summary>
[TestClass]
public class AssemblyMetadataTests
{
	const string Source = """
		[assembly: System.Reflection.AssemblyMetadata( "Ident", "package.local.example" )]
		[assembly: System.Reflection.AssemblyMetadata( "Empty", null )]
		[assembly: System.Reflection.AssemblyMetadata( value: "2", key: "Second" )]
		[assembly: Decoy.AssemblyMetadata( "Ident", "decoy" )]
		[assembly: System.Diagnostics.Debuggable( System.Diagnostics.DebuggableAttribute.DebuggingModes.Default )]

		namespace Decoy
		{
			[System.AttributeUsage( System.AttributeTargets.Assembly, AllowMultiple = true )]
			public sealed class AssemblyMetadataAttribute : System.Attribute
			{
				public AssemblyMetadataAttribute( string key, string value ) { }
			}
		}
		""";

	static byte[] Compile()
	{
		var references = new[] { MetadataReference.CreateFromFile( typeof( object ).Assembly.Location ) };
		var compilation = CSharpCompilation.Create( "package.local.example", [CSharpSyntaxTree.ParseText( Source )], references,
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );

		using var stream = new MemoryStream();
		var emit = compilation.Emit( stream );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );
		return stream.ToArray();
	}

	[TestMethod]
	public void ReadsOnlyAssemblyMetadataInOrder()
	{
		var values = AssemblyMetadata.GetMetadataValues( Compile() );

		CollectionAssert.AreEqual( new KeyValuePair<string, string>[]
		{
			new( "Ident", "package.local.example" ),
			new( "Empty", null ),
			new( "Second", "2" ),
		}, values );
	}

	[TestMethod]
	public void MatchesEveryAttributeRead()
	{
		var bytes = Compile();

		var expected = AssemblyMetadata.GetCustomAttributes( bytes )
			.Where( a => a.AttributeFullName == "System.Reflection.AssemblyMetadataAttribute" && a.Arguments.Length == 2 )
			.Select( a => new KeyValuePair<string, string>( (string)a.Arguments[0], (string)a.Arguments[1] ) )
			.ToArray();

		CollectionAssert.AreEqual( expected, AssemblyMetadata.GetMetadataValues( bytes ) );
	}
}
