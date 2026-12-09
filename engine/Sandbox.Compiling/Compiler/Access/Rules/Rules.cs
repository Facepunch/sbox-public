using System.Collections.Generic;

namespace Sandbox;

// Prefixes: none = allow, ! = deny override, - = hard block, + = block carve-out.
internal static partial class Rules
{
	internal static string[] All =>
	[
		.. BaseAccess,
		.. Types,
		.. Numerics,
		.. Reflection,
		.. Exceptions,
		.. Diagnostics,
		.. Async,
		.. CompilerGenerated,

		"-System.Runtime.CompilerServices.Unsafe.*",
		"+System.Runtime.CompilerServices.Unsafe.SizeOf<*>()",
		"-System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan*",
		"-System.Runtime.InteropServices.MemoryMarshal.CreateSpan*",
		"-System.Span`1.GetPinnableReference()",
		"-System.ReadOnlySpan`1.GetPinnableReference()",

		// Backstop - whitelisted builds compile without /unsafe, so source can't name a pointer anyway.
		"-System.Span`1..ctor( System.Void*, System.Int32 )",
		"-System.ReadOnlySpan`1..ctor( System.Void*, System.Int32 )",
		"-System.Runtime.CompilerServices.InlineArray*",
		"-System.Runtime.CompilerServices.InlineArrayAttribute*",
		"-System.Runtime.CompilerServices.ExtensionMarkerAttribute",
		"-System.Runtime.CompilerServices.ParamCollectionAttribute",
		"-System.Runtime.CompilerServices.SkipLocalsInitAttribute*",
		"-System.Runtime.CompilerServices.UnsafeAccessorAttribute*",
		"-System.Runtime.CompilerServices.UnsafeAccessorTypeAttribute*",
		"-System.Runtime.CompilerServices.UnsafeAccessorKind",
		"-System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute*",
		"-System.Runtime.CompilerServices.ModuleInitializerAttribute*",
		"-System.Runtime.CompilerServices.InterceptsLocationAttribute*",
		"-System.Runtime.CompilerServices.AsyncMethodBuilderAttribute*",

		// Type equivalence: the runtime casts between same-named types of two assemblies that carry these.
		"-System.Runtime.InteropServices.TypeIdentifierAttribute*",
		"-System.Runtime.InteropServices.ComEventInterfaceAttribute*",
		"-System.Runtime.InteropServices.ImportedFromTypeLibAttribute*",
		"-System.Runtime.InteropServices.PrimaryInteropAssemblyAttribute*",
		// These copy into arrays rented from the shared ArrayPool with ICollection<T>.CopyTo, the generator sends them to SafeLinqExtensions
		"-System.Linq.Enumerable.Concat<TSource>(*",
		"-System.Linq.Enumerable.SelectMany<TSource,TResult>( System.Collections.Generic.IEnumerable`1<TSource>, System.Func`2<TSource,System.Collections.Generic.IEnumerable`1<TResult>> )",
		// Its Select fast path reinterprets the selector and reads an object[] element twice, the generator sends it to SafeLinqExtensions
		"-System.Linq.Enumerable.OfType<TResult>( System.Collections.IEnumerable )",
	];

	// Framework classes a package type may have in its base chain. Anything else the framework could call back with its internals
	internal static readonly HashSet<string> DerivableFrameworkTypes =
	[
		"System.Object",
		"System.MarshalByRefObject",
		"System.StringComparer",
		"System.Random",
		"System.Lazy`1",
		"System.Threading.CancellationTokenSource",
		"System.Threading.Tasks.TaskCompletionSource",
		"System.Threading.Tasks.TaskCompletionSource`1",
		"System.Collections.Concurrent.ConcurrentDictionary`2",
		"System.Text.Json.JsonNamingPolicy",
		"System.Text.Json.Serialization.JsonConverter",
		"System.Text.Json.Serialization.JsonConverter`1",
		"System.Text.Json.Serialization.JsonConverterFactory",
		"System.Text.Json.Serialization.JsonStringEnumConverter",
		"System.Text.Json.Serialization.JsonStringEnumConverter`1",
	];

	// These and every framework class derived from them. Streams, readers and writers are redirected or have their buffer overloads in NoOverride
	internal static readonly HashSet<string> DerivableFrameworkFamilies =
	[
		"System.Attribute",
		"System.EventArgs",
		"System.Exception",
		"System.IO.Stream",
		"System.IO.TextReader",
		"System.IO.TextWriter",
		"System.IO.BinaryReader",
		"System.IO.BinaryWriter",
	];

	// Bounds-checked collections and comparers whose virtuals only ever see items, keys or the collection itself
	internal static readonly HashSet<string> DerivableFrameworkNamespaces =
	[
		"System.Collections.Generic",
		"System.Collections.ObjectModel",
	];

	// Overloads that are handed a caller's array, unfilled buffer or stream. The single value and ReadOnlySpan overloads stay open
	internal static readonly HashSet<string> NoOverride =
	[
		"System.IO.Stream.Read( System.Byte[], System.Int32, System.Int32 )",
		"System.IO.Stream.Read( System.Span`1<System.Byte> )",
		"System.IO.Stream.Write( System.Byte[], System.Int32, System.Int32 )",
		"System.IO.Stream.ReadAsync( System.Byte[], System.Int32, System.Int32, System.Threading.CancellationToken )",
		"System.IO.Stream.ReadAsync( System.Memory`1<System.Byte>, System.Threading.CancellationToken )",
		"System.IO.Stream.WriteAsync( System.Byte[], System.Int32, System.Int32, System.Threading.CancellationToken )",
		"System.IO.Stream.WriteAsync( System.ReadOnlyMemory`1<System.Byte>, System.Threading.CancellationToken )",
		"System.IO.Stream.CopyTo( System.IO.Stream, System.Int32 )",
		"System.IO.Stream.CopyToAsync( System.IO.Stream, System.Int32, System.Threading.CancellationToken )",
		"System.IO.Stream.BeginRead( System.Byte[], System.Int32, System.Int32, System.AsyncCallback, System.Object )",
		"System.IO.Stream.EndRead( System.IAsyncResult )",
		"System.IO.Stream.BeginWrite( System.Byte[], System.Int32, System.Int32, System.AsyncCallback, System.Object )",
		"System.IO.Stream.EndWrite( System.IAsyncResult )",

		"System.Random.NextBytes( System.Span`1<System.Byte> )",

		"System.IO.TextWriter.Write( System.Char[] )",
		"System.IO.TextWriter.Write( System.Char[], System.Int32, System.Int32 )",
		"System.IO.TextWriter.WriteLine( System.Char[] )",
		"System.IO.TextWriter.WriteLine( System.Char[], System.Int32, System.Int32 )",
		"System.IO.TextWriter.WriteAsync( System.Char[], System.Int32, System.Int32 )",
		"System.IO.TextWriter.WriteLineAsync( System.Char[], System.Int32, System.Int32 )",
		"System.IO.TextWriter.WriteAsync( System.ReadOnlyMemory`1<System.Char>, System.Threading.CancellationToken )",
		"System.IO.TextWriter.WriteLineAsync( System.ReadOnlyMemory`1<System.Char>, System.Threading.CancellationToken )",

		"System.IO.TextReader.Read( System.Char[], System.Int32, System.Int32 )",
		"System.IO.TextReader.Read( System.Span`1<System.Char> )",
		"System.IO.TextReader.ReadBlock( System.Char[], System.Int32, System.Int32 )",
		"System.IO.TextReader.ReadBlock( System.Span`1<System.Char> )",
		"System.IO.TextReader.ReadAsync( System.Char[], System.Int32, System.Int32 )",
		"System.IO.TextReader.ReadAsync( System.Memory`1<System.Char>, System.Threading.CancellationToken )",
		"System.IO.TextReader.ReadBlockAsync( System.Char[], System.Int32, System.Int32 )",
		"System.IO.TextReader.ReadBlockAsync( System.Memory`1<System.Char>, System.Threading.CancellationToken )",

		"System.IO.BinaryWriter.Write( System.Byte[], System.Int32, System.Int32 )",
	];
}
