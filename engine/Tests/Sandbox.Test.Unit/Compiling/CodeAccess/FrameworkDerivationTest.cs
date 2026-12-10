using System.Linq;

namespace CompilingTests.CodeAccess;

// Game code may only derive from framework classes reviewed for it. The framework calls back into the rest with its own internals
[TestClass]
[DoNotParallelize]
public class FrameworkDerivationTest
{
	static CodeAccessGate.Result Verify( string source )
	{
		var result = CodeAccessGate.Verify( source, runGenerator: true );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		return result;
	}

	[DataTestMethod]
	[DataRow( "public class P : System.Attribute { }", DisplayName = "Attribute" )]
	[DataRow( "public class P : System.ComponentModel.DescriptionAttribute { }", DisplayName = "Framework attribute" )]
	[DataRow( "public class P : System.Exception { public P() : base( \"x\" ) { } }", DisplayName = "Exception" )]
	[DataRow( "public class P : System.InvalidOperationException { }", DisplayName = "Framework exception" )]
	[DataRow( "public class P : System.Text.Json.Serialization.JsonConverter<int> { public override int Read( ref System.Text.Json.Utf8JsonReader reader, System.Type type, System.Text.Json.JsonSerializerOptions options ) => 0; public override void Write( System.Text.Json.Utf8JsonWriter writer, int value, System.Text.Json.JsonSerializerOptions options ) { } }", DisplayName = "JsonConverter" )]
	[DataRow( "public class P : System.Text.Json.Serialization.JsonConverterFactory { public override bool CanConvert( System.Type type ) => false; public override System.Text.Json.Serialization.JsonConverter CreateConverter( System.Type type, System.Text.Json.JsonSerializerOptions options ) => null; }", DisplayName = "JsonConverterFactory" )]
	[DataRow( "public class P : System.Collections.Generic.List<string> { }", DisplayName = "List" )]
	[DataRow( "public class P : System.Collections.Generic.Dictionary<int, string> { }", DisplayName = "Dictionary" )]
	[DataRow( "public class P : System.Collections.Generic.HashSet<int> { }", DisplayName = "HashSet" )]
	[DataRow( "public class P : System.Collections.ObjectModel.ObservableCollection<int> { }", DisplayName = "ObservableCollection" )]
	[DataRow( "public class P : System.Collections.ObjectModel.KeyedCollection<int, string> { protected override int GetKeyForItem( string item ) => item.Length; }", DisplayName = "KeyedCollection" )]
	[DataRow( "public class P : System.Collections.Generic.Comparer<int> { public override int Compare( int x, int y ) => x - y; }", DisplayName = "Comparer" )]
	[DataRow( "public class P : System.Collections.Generic.EqualityComparer<int> { public override bool Equals( int x, int y ) => x == y; public override int GetHashCode( int x ) => x; }", DisplayName = "EqualityComparer" )]
	[DataRow( "public class P : System.StringComparer { public override int Compare( string x, string y ) => 0; public override bool Equals( string x, string y ) => true; public override int GetHashCode( string s ) => 0; }", DisplayName = "StringComparer" )]
	[DataRow( "public class P : System.EventArgs { }", DisplayName = "EventArgs" )]
	[DataRow( "public class P : System.ComponentModel.PropertyChangedEventArgs { public P() : base( \"x\" ) { } }", DisplayName = "PropertyChangedEventArgs" )]
	[DataRow( "public class P : System.Collections.Specialized.NotifyCollectionChangedEventArgs { public P() : base( System.Collections.Specialized.NotifyCollectionChangedAction.Reset ) { } }", DisplayName = "NotifyCollectionChangedEventArgs" )]
	[DataRow( "public class P : System.Random { public override int Next() => 4; }", DisplayName = "Random" )]
	[DataRow( "public class P : System.Threading.CancellationTokenSource { protected override void Dispose( bool disposing ) => base.Dispose( disposing ); }", DisplayName = "CancellationTokenSource" )]
	[DataRow( "public class P : System.Threading.Tasks.TaskCompletionSource { }", DisplayName = "TaskCompletionSource" )]
	[DataRow( "public class P : System.Threading.Tasks.TaskCompletionSource<int> { }", DisplayName = "TaskCompletionSource<T>" )]
	[DataRow( "public class P : System.Lazy<int> { public P() : base( () => 1 ) { } }", DisplayName = "Lazy" )]
	[DataRow( "public class P : System.Collections.Concurrent.ConcurrentDictionary<int, string> { }", DisplayName = "ConcurrentDictionary" )]
	[DataRow( "public class P : Sandbox.CaseInsensitiveConcurrentDictionary<int> { }", DisplayName = "Engine type over ConcurrentDictionary" )]
	[DataRow( "public class P : System.Text.Json.JsonNamingPolicy { public override string ConvertName( string name ) => name; }", DisplayName = "JsonNamingPolicy" )]
	[DataRow( "public class P : System.Text.Json.Serialization.JsonStringEnumConverter { }", DisplayName = "JsonStringEnumConverter" )]
	[DataRow( "public enum E { A } public class P : System.Text.Json.Serialization.JsonStringEnumConverter<E> { }", DisplayName = "JsonStringEnumConverter<T>" )]
	[DataRow( "public class P : System.IO.MemoryStream { }", DisplayName = "Framework stream" )]
	[DataRow( "public class P : System.IO.TextWriter { public override System.Text.Encoding Encoding => null; public override void Write( char value ) { } }", DisplayName = "TextWriter" )]
	[DataRow( "public class A { } public class P : A { }", DisplayName = "Package type" )]
	[DataRow( "public class P : Sandbox.Component { }", DisplayName = "Engine type" )]
	public void ReviewedBase_Is_Allowed( string source )
	{
		var result = Verify( source );

		Assert.AreEqual( 0, result.Denied.Count, $"Control must pass: {result}" );
	}

	[DataTestMethod]
	[DataRow( "public class P : System.Threading.SynchronizationContext { }", "System.Threading.SynchronizationContext" )]
	[DataRow( "public class P : System.Net.Http.HttpContent { protected override System.Threading.Tasks.Task SerializeToStreamAsync( System.IO.Stream stream, System.Net.TransportContext context ) => null; protected override bool TryComputeLength( out long length ) { length = 0; return false; } }", "System.Net.Http.HttpContent" )]
	[DataRow( "public class P : System.Globalization.CultureInfo { public P() : base( \"en-US\" ) { } }", "System.Globalization.CultureInfo" )]
	[DataRow( "public class P : System.Text.RegularExpressions.Regex { }", "System.Text.RegularExpressions.Regex" )]
	[DataRow( "public class P : System.Text.EncoderFallback { public override int MaxCharCount => 1; public override System.Text.EncoderFallbackBuffer CreateFallbackBuffer() => null; }", "System.Text.EncoderFallback" )]
	public void UnreviewedBase_Is_Rejected( string source, string expected )
	{
		var result = Verify( source );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( $"'{expected}' can't be used as a base class" ) ), $"Expected {expected} to be refused as a base: {result}" );
	}

	// A package base doesn't launder an unreviewed framework class further down the chain
	[TestMethod]
	public void UnreviewedBase_BehindAPackageType_Is_Rejected()
	{
		var result = Verify( "public class A : System.Threading.SynchronizationContext { }\npublic class P : A { }" );

		Assert.AreEqual( 2, result.Denied.Count( x => x.Contains( "'System.Threading.SynchronizationContext' can't be used as a base class" ) ), $"Expected both declarations refused: {result}" );
	}

	// MarshalByRefObject sits under every stream, reader and writer, so reaching it through an allowed family is fine
	[TestMethod]
	public void ReviewedFamily_OverAnInternalBase_Is_Allowed()
	{
		var result = Verify( "public class A : System.IO.MemoryStream { } public class P : A { }" );

		Assert.AreEqual( 0, result.Denied.Count, $"Control must pass: {result}" );
	}
}
