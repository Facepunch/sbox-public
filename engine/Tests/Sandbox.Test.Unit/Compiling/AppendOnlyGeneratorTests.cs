using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Sandbox.Generator;
using System.Linq;
using System.Threading;

namespace CompilingTests;

[TestClass]
public class AppendOnlyGeneratorTests
{
	sealed class Schema( string text ) : AdditionalText
	{
		public override string Path => "AppendOnly.schema";
		public override SourceText GetText( CancellationToken cancellationToken = default ) => SourceText.From( text );
	}

	static string Check( string declaration, string schema = "Message A:int B:int" ) =>
		Run( declaration, schema ).Diagnostics.FirstOrDefault()?.Id;

	static GeneratorDriverRunResult Run( string declaration, string schema )
	{
		var source = """
			namespace Sandbox
			{
				public class RpcAttribute : System.Attribute { }
				public static partial class Rpc
				{
					public class HostAttribute : RpcAttribute { }
				}
				internal class BytePack
				{
					internal class AppendOnlyAttribute : System.Attribute { }
				}
			}
			""" + declaration;
		var compilation = CSharpCompilation.Create( "Test", [CSharpSyntaxTree.ParseText( source )],
			[MetadataReference.CreateFromFile( typeof( object ).Assembly.Location )] );
		var driver = CSharpGeneratorDriver.Create( [new AppendOnlyGenerator().AsSourceGenerator()], [new Schema( schema )] );
		return driver.RunGenerators( compilation ).GetRunResult();
	}

	[DataTestMethod]
	[DataRow( "public int B, A;" )]
	[DataRow( "public int A;" )]
	[DataRow( "public long A; public int B;" )]
	[DataRow( "public int A, C, B;" )]
	public void RejectsLayoutChanges( string fields )
	{
		Assert.AreEqual( "SBPK001", Check( $"[Sandbox.BytePack.AppendOnly] struct Message {{ {fields} }}" ) );
	}

	[TestMethod]
	public void NestedMessagesNeedTheirOwnBoundaries()
	{
		const string message = "[Sandbox.BytePack.AppendOnly] struct Message { public Item[] Items; }";
		Assert.AreEqual( "SBPK001", Check( message + "struct Item { public int A; }", "Message Items:Item[]" ) );
		Assert.IsNull( Check( message + "[Sandbox.BytePack.AppendOnly] struct Item { public int A; }", "Message Items:Item[]\nItem A:int" ) );
	}

	[TestMethod]
	public void TracksRecordPropertiesAndExtensions()
	{
		const string message = "[Sandbox.BytePack.AppendOnly] record struct Message(int A) { public int B { get; set; } public int C; }";
		Assert.AreEqual( "SBPK002", Check( message ) );
		Assert.IsNull( Check( message, "Message A:int B:int\nMessage C:int" ) );
		Assert.AreEqual( "SBPK001", Check( "struct Message { public int A, B; }" ) );
		Assert.AreEqual( "SBPK001", Check( "" ) );
	}

	[DataTestMethod]
	[DataRow( "int b, int a" )]
	[DataRow( "int a" )]
	[DataRow( "int a, long b" )]
	[DataRow( "int a, int b, int c" )]
	public void RejectsIncompatibleRpcParameters( string parameters )
	{
		var method = $"class Door {{ [Sandbox.Rpc.Host] void Open({parameters}) {{ }} }}";
		Assert.AreEqual( "SBPK001", Check( method, "rpc:Door.Open a:int b:int" ) );
	}

	[TestMethod]
	public void ChangingTheRpcTargetBreaksTheLayout()
	{
		const string method = "class Door { [Sandbox.Rpc.Host] static void Open() { } }";
		Assert.IsNull( Check( method, "rpc:static:Door.Open" ) );
		Assert.IsTrue( Run( method, "rpc:Door.Open" ).Diagnostics.Any( d => d.Id == "SBPK001" ) );
	}

	[TestMethod]
	public void RpcExtensionsNeedDefaultsEvenAfterRecording()
	{
		const string method = "class Door { [Sandbox.Rpc.Host] void Open(int a) { } }";
		Assert.IsNull( Check( method, "rpc:Door.Open a:int" ) );
		Assert.AreEqual( "SBPK001", Check( method, "rpc:Door.Open\nrpc:Door.Open a:int" ) );
		Assert.AreEqual( "SBPK002", Check( method.Replace( "int a", "" ), "" ) );
	}

	[TestMethod]
	public void RpcExtensionsKeepTheFirstSignatureOnTheWire()
	{
		const string method = "class Door { [Sandbox.Rpc.Host] void Open(int a = 1, bool b = true, int c = 2) { } }";
		const string schema = "rpc:Door.Open a:int\nrpc:Door.Open b:bool\nrpc:Door.Open c:int";
		var result = Run( method, schema );
		Assert.AreEqual( 0, result.Diagnostics.Length );
		var generated = result.GeneratedTrees.Single().ToString();
		var wire = "Void.Door.Open.Int32".FastHash();
		var local = "Void.Door.Open.Int32,Boolean,Int32".FastHash();
		StringAssert.Contains( generated, $"{local} => {wire}" );
		StringAssert.Contains( generated, $"{wire} => {local}" );
	}
}
