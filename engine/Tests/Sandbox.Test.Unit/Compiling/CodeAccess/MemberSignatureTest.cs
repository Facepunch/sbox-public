using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CompilingTests.CodeAccess;

// Scripts are checked against the rules through reflection, so a reflected member must read as its Roslyn symbol does
[TestClass]
[DoNotParallelize]
public class MemberSignatureTest
{
	static readonly System.Type[] Framework =
	[
		typeof( Enumerable ), typeof( Stream ), typeof( TextReader ), typeof( System.Random ),
		typeof( System.Array ), typeof( List<> ), typeof( Dictionary<,> ), typeof( Dictionary<,>.Enumerator ), typeof( System.MemoryExtensions ),
		typeof( CollectionExtensions ), typeof( System.Text.Json.JsonSerializer ), typeof( System.Threading.Tasks.Task<> ),
	];

	[TestMethod]
	public void ReflectedFrameworkMembers_MatchTheirSymbols()
	{
		var compilation = CSharpCompilation.Create( "signature-fixture", [], FrameworkReferences.All.Values );
		foreach ( var type in Framework )
		{
			var symbol = compilation.GetTypeByMetadataName( type.FullName );
			Assert.IsNotNull( symbol, type.FullName );
			Assert.AreEqual( SymbolSignature.Type( symbol ), MemberSignature.Type( type ) );

			// Reference assemblies leave out a few runtime members, so match from the symbol side
			var reflected = type.GetMembers( BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly )
				.OfType<MethodBase>().Select( MemberSignature.Method ).ToHashSet();
			var symbols = symbol.GetMembers().OfType<IMethodSymbol>().Where( x => x.DeclaredAccessibility == Accessibility.Public && !x.IsImplicitlyDeclared ).ToArray();
			Assert.IsTrue( symbols.Length > 0, type.FullName );

			foreach ( var method in symbols )
				Assert.IsTrue( reflected.Contains( SymbolSignature.Method( method ) ), $"{SymbolSignature.Method( method )} has no reflected member on {type}" );
		}
	}

	[TestMethod]
	public void ConstructedMembers_ReadAsTheirDefinition()
	{
		var concat = typeof( Enumerable ).GetMethod( nameof( Enumerable.Concat ) ).MakeGenericMethod( typeof( byte ) );
		Assert.AreEqual( "System.Linq.Enumerable.Concat<TSource>( System.Collections.Generic.IEnumerable`1<TSource>, System.Collections.Generic.IEnumerable`1<TSource> )", MemberSignature.Method( concat ) );

		var tryGetValue = typeof( Dictionary<string, int> ).GetMethod( nameof( Dictionary<string, int>.TryGetValue ) );
		Assert.AreEqual( "System.Collections.Generic.Dictionary`2.TryGetValue( TKey, TValue& )", MemberSignature.Method( tryGetValue ) );
	}

	// The runtime keeps Concat's and SelectMany's pooled arrays to itself and OfType's selector on elements it type tested,
	// so LINQ is left to the runtime; the hard blocks still reach reflected members, carve-outs included
	[TestMethod]
	public void HardBlocks_AreDenied_AndLinqIsNot()
	{
		var rules = AccessRules.Instance;
		var linq = typeof( Enumerable ).GetMethods( BindingFlags.Public | BindingFlags.Static );
		Assert.IsFalse( linq.Where( x => x.Name is nameof( Enumerable.Concat ) or nameof( Enumerable.SelectMany ) or nameof( Enumerable.OfType )
			or nameof( Enumerable.Where ) or nameof( Enumerable.Select ) or nameof( Enumerable.ToList ) ).Any( rules.IsDenied ) );

		var unsafeMethods = typeof( System.Runtime.CompilerServices.Unsafe ).GetMethods( BindingFlags.Public | BindingFlags.Static );
		Assert.IsTrue( unsafeMethods.Where( x => x.Name != "SizeOf" ).All( rules.IsDenied ) );
		Assert.IsFalse( rules.IsDenied( typeof( System.Runtime.CompilerServices.Unsafe ).GetMethod( "SizeOf" ) ) );
		Assert.IsTrue( typeof( System.Runtime.InteropServices.MemoryMarshal ).GetMethods().Where( x => x.Name == "CreateSpan" ).All( rules.IsDenied ) );
	}

	[TestMethod]
	public void DenyRules_ApplyToTheirAssembly()
	{
		var rules = AccessRules.Instance;
		Assert.IsTrue( rules.IsDenied( typeof( System.Text.Encoding ).GetMethod( "RegisterProvider" ) ) );
		Assert.IsTrue( rules.IsDenied( typeof( System.Text.Encoding ).GetMethod( "CreateTranscodingStream" ) ) );
		// The runtime gives sandboxed code a Shared pool of its own
		Assert.IsFalse( rules.IsDenied( typeof( System.Buffers.ArrayPool<byte> ).GetProperty( "Shared" ) ) );
		Assert.IsTrue( rules.IsDenied( typeof( System.Globalization.CultureInfo ).GetProperty( "CurrentCulture" ) ) );
		Assert.IsTrue( rules.IsDenied( typeof( StreamReader ).GetConstructor( [typeof( string )] ) ) );
		Assert.IsFalse( rules.IsDenied( typeof( System.Globalization.CultureInfo ).GetProperty( "InvariantCulture" ) ) );
		Assert.IsFalse( rules.IsDenied( typeof( MemoryStream ).GetMethod( "ToArray" ) ) );
	}

	[TestMethod]
	public void Derivation_MatchesTheCompiledCodeCheck()
	{
		Assert.IsTrue( AccessRules.IsDerivable( typeof( object ) ) );
		Assert.IsTrue( AccessRules.IsDerivable( typeof( System.Random ) ) );
		Assert.IsTrue( AccessRules.IsDerivable( typeof( System.ArgumentException ) ) );
		Assert.IsTrue( AccessRules.IsDerivable( typeof( MemoryStream ) ) );
		Assert.IsTrue( AccessRules.IsDerivable( typeof( List<int> ) ) );
		Assert.IsFalse( AccessRules.IsDerivable( typeof( System.Threading.Tasks.Task ) ) );
		Assert.IsFalse( AccessRules.IsDerivable( typeof( System.Threading.Tasks.Task<int> ) ) );
		Assert.IsFalse( AccessRules.IsDerivable( typeof( System.Threading.SynchronizationContext ) ) );
	}

	[TestMethod]
	public void NoOverride_FollowsTheSlotToItsRoot()
	{
		Assert.IsTrue( AccessRules.IsNoOverride( typeof( Stream ).GetMethod( "Read", [typeof( byte[] ), typeof( int ), typeof( int )] ) ) );
		Assert.IsTrue( AccessRules.IsNoOverride( typeof( MemoryStream ).GetMethod( "Read", [typeof( byte[] ), typeof( int ), typeof( int )] ) ) );
		Assert.IsTrue( AccessRules.IsNoOverride( typeof( System.Random ).GetMethod( "NextBytes", [typeof( System.Span<byte> )] ) ) );
		Assert.IsFalse( AccessRules.IsNoOverride( typeof( System.Random ).GetMethod( "Next", System.Type.EmptyTypes ) ) );
		Assert.IsFalse( AccessRules.IsNoOverride( typeof( Stream ).GetMethod( "ReadByte" ) ) );
	}
}
