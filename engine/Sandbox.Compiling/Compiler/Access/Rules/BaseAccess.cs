namespace Sandbox;

internal static partial class Rules
{
	internal static string[] BaseAccess = new[]
	{
		"Sandbox.Engine/*",
		"Sandbox.System/*",
		"Sandbox.Filesystem/*",
		"Sandbox.Bind/*",
		"Sandbox.Reflection/*",
		"Sandbox.Mounting/*",
		"Microsoft.AspNetCore.Components/*", // this is our fake razor assembly

		"System.Private.CoreLib/System.IDisposable*",
		"System.Private.CoreLib/System.IAsyncDisposable*",

		"System.Private.CoreLib/System.Collections.*",
		// CopyTo writes through a pointer bounded by the length, which only this setter changes after construction
		"!System.Private.CoreLib/System.Collections.BitArray.set_Length*",
		"System.Collections/System.Collections.*",
		"System.Collections.Immutable/System.Collections.Immutable.*",
		"System.Collections.Immutable/System.Collections.Frozen.*",
		"System.Collections.Immutable/System.Linq.ImmutableArrayExtensions.*",
		"System.ObjectModel/System.Collections.ObjectModel.*",
		"System.ObjectModel/System.Collections.Specialized.*",

		"System.Private.CoreLib/System.Math*",
		"System.Private.CoreLib/System.Globalization*",
		// The ambient culture formats and loads resources for the engine and the menu too
		"!System.Private.CoreLib/System.Globalization.CultureInfo.set_Current*",
		"!System.Private.CoreLib/System.Globalization.CultureInfo.set_DefaultThreadCurrent*",

		"System.Linq/*",

		"System.Private.CoreLib/System.IEquatable*",
		"System.Private.CoreLib/System.IComparable*",
		"System.Private.CoreLib/System.Comparison*",
		"System.Private.CoreLib/System.IO.BinaryWriter*",
		"System.Private.CoreLib/System.IO.BinaryReader*",
		"!System.Private.CoreLib/System.IO.BinaryReader..ctor*", // packages create SafeBinaryReader
		"System.Private.CoreLib/System.Activator.CreateInstance<T>()",
		"System.Private.CoreLib/System.Guid*",
		"System.Private.CoreLib/System.IO.MemoryStream*",
		"System.Private.CoreLib/System.IO.Stream",
		"System.Private.CoreLib/System.IO.Stream.*",
		"System.Private.CoreLib/System.Threading.CancellationToken*",
		"System.Private.CoreLib/System.Threading.CancellationTokenSource*",
		"System.Private.CoreLib/System.Enum*",
		"System.Private.CoreLib/System.Environment.get_CurrentManagedThreadId()",
		"System.Private.CoreLib/System.Environment.get_StackTrace()",
		"System.Private.CoreLib/System.DateTime*",
		"System.Private.CoreLib/System.DayOfWeek*",
		"System.Private.CoreLib/System.HashCode*",
		"System.Private.CoreLib/System.StringSplitOptions*",
		"System.Private.CoreLib/System.ValueTuple*",
		"System.Private.CoreLib/System.Tuple*",
		"System.Private.CoreLib/System.Random*",
		"System.Private.CoreLib/System.MemoryExtensions*",
		"System.Private.CoreLib/System.IFormattable*",
		"System.Private.CoreLib/System.IFormatProvider",
		"System.Private.CoreLib/System.Version*",
		"System.Private.CoreLib/System.MidpointRounding*",
		"System.Private.CoreLib/System.Lazy*",

		"System.Private.CoreLib/System.Threading.Interlocked*",
		"System.Private.CoreLib/System.Threading.Monitor.Enter(*",
		"System.Private.CoreLib/System.Threading.Monitor.Exit(*",

		"System.Private.CoreLib/System.Threading.SemaphoreSlim*",
		"System.Private.CoreLib/System.Threading.SemaphoreFullException*",

		// Do not whitelist constructors or CreateDelegate
		"System.Private.CoreLib/System.Delegate",
		"System.Private.CoreLib/System.Delegate.Combine(*",
		"System.Private.CoreLib/System.Delegate.Remove(*",
		"System.Private.CoreLib/System.Delegate.GetInvocationList()",
		"System.Private.CoreLib/System.Delegate.DynamicInvoke( System.Object[] )",
		"System.Private.CoreLib/System.Delegate.op_Equality( System.Delegate, System.Delegate )",
		"System.Private.CoreLib/System.Delegate.op_Inequality( System.Delegate, System.Delegate )",

		"System.Private.CoreLib/System.GC.SuppressFinalize(*",

		"System.Private.CoreLib/System.RuntimeFieldHandle",
		"System.Private.CoreLib/System.Runtime.CompilerServices.RuntimeHelpers.InitializeArray( System.Array, System.RuntimeFieldHandle )",
		"System.Private.CoreLib/System.Runtime.CompilerServices.RuntimeHelpers.CreateSpan<T>( System.RuntimeFieldHandle )",
		"System.Private.CoreLib/System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack()",

		"System.Private.CoreLib/System.IO.Path.*",
		"!System.Private.CoreLib/System.IO.Path.Exists(*",
		"!System.Private.CoreLib/System.IO.Path.GetFullPath(*",
		"!System.Private.CoreLib/System.IO.Path.GetTempFileName(*",
		"!System.Private.CoreLib/System.IO.Path.GetTempPath(*",

		"System.Private.CoreLib/System.IO.FileMode",
		"System.Private.CoreLib/System.IO.SeekOrigin",

		"System.Private.CoreLib/System.Text.*",
		// A registered provider decodes text for the whole process from then on
		"!System.Private.CoreLib/System.Text.Encoding.RegisterProvider(*",
		"!System.Private.CoreLib/System.Text.StringBuilder*", // not thread safe, packages get SafeStringBuilder
		// Calls racing on one codec share its fallback buffer, packages get locked ones from SafeEncoding
		"!System.Private.CoreLib/System.Text.*Encoding.GetDecoder(*",
		"!System.Private.CoreLib/System.Text.*Encoding.GetEncoder(*",
		// The locked wrappers can't forward these, and their own fallback buffer isn't the one the codec uses
		"!System.Private.CoreLib/System.Text.Decoder.set_Fallback*",
		"!System.Private.CoreLib/System.Text.Encoder.set_Fallback*",
		"!System.Private.CoreLib/System.Text.Decoder.get_FallbackBuffer*",
		"!System.Private.CoreLib/System.Text.Encoder.get_FallbackBuffer*",
		"!System.Private.CoreLib/System.Text.Encoding.CreateTranscodingStream(*", // its async reads and writes run its codecs unlocked
		"System.Text.RegularExpressions/System.Text.RegularExpressions.*",

		"System.Private.CoreLib/System.Buffers.ArrayPool*",
		"!System.Private.CoreLib/System.Buffers.ArrayPool`1.get_Shared()",

		"System.Private.CoreLib/System.Convert.ToInt32*",

		"System.Private.CoreLib/System.TimeSpan*",

		"System.Private.CoreLib/System.RuntimeTypeHandle",


		"System.Private.CoreLib/System.StringComparison",


		"System.Private.CoreLib/System.Attribute*",
		"System.Private.CoreLib/System.AttributeUsageAttribute*",
		"System.Private.CoreLib/System.FlagsAttribute*",
		"System.Private.CoreLib/System.Runtime.CompilerServices.ITuple*",
		"System.Private.CoreLib/System.Runtime.CompilerServices.TupleElementNamesAttribute*",
		"System.Private.CoreLib/System.Runtime.CompilerServices.IsReadOnlyAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.IsExternalInit",
		"System.Private.CoreLib/System.Runtime.CompilerServices.ExtensionAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.IteratorStateMachineAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.AsyncStateMachineAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.CompilerGeneratedAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.PreserveBaseOverridesAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.IsByRefLikeAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.RequiredMemberAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.RequiresLocationAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.CallerMemberNameAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.CallerFilePathAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.CallerLineNumberAttribute",
		"System.Private.CoreLib/System.Runtime.InteropServices.InAttribute",
		// Pseudo-attributes compile to metadata flags, so the IL check never saw them as attributes
		"System.Private.CoreLib/System.Runtime.InteropServices.OutAttribute",
		"System.Private.CoreLib/System.Runtime.InteropServices.OptionalAttribute",
		"System.Private.CoreLib/System.SerializableAttribute",
		"System.Private.CoreLib/System.NonSerializedAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.MethodImplAttribute*",
		"System.Private.CoreLib/System.Runtime.CompilerServices.MethodImplOptions",
		"System.Private.CoreLib/System.ComponentModel.EditorBrowsableAttribute*",
		"System.Private.CoreLib/System.ObsoleteAttribute*",
		"System.Private.CoreLib/System.Diagnostics.DebuggerDisplayAttribute*",
		"System.Private.CoreLib/System.Diagnostics.ConditionalAttribute*",
		"System.Private.CoreLib/System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute",
		"System.Private.CoreLib/System.ThreadStaticAttribute*",

		// System.Span<T> - expanded explicitly with WhitelistGen (no wildcards). The void* ctor and
		// GetPinnableReference() are hard blocked in Rules, so they're deliberately absent here.
		"System.Private.CoreLib/System.Span`1",
		"System.Private.CoreLib/System.Span`1..ctor( T& )",
		"System.Private.CoreLib/System.Span`1..ctor( T[] )",
		"System.Private.CoreLib/System.Span`1..ctor( T[], System.Int32, System.Int32 )",
		"System.Private.CoreLib/System.Span`1.Clear()",
		"System.Private.CoreLib/System.Span`1.CopyTo( System.Span`1<T> )",
		"System.Private.CoreLib/System.Span`1.Equals( System.Object )",
		"System.Private.CoreLib/System.Span`1.Fill( T )",
		"System.Private.CoreLib/System.Span`1.GetEnumerator()",
		"System.Private.CoreLib/System.Span`1.GetHashCode()",
		"System.Private.CoreLib/System.Span`1.GetPinnableReference()",
		"System.Private.CoreLib/System.Span`1.Slice( System.Int32 )",
		"System.Private.CoreLib/System.Span`1.Slice( System.Int32, System.Int32 )",
		"System.Private.CoreLib/System.Span`1.ToArray()",
		"System.Private.CoreLib/System.Span`1.ToString()",
		"System.Private.CoreLib/System.Span`1.TryCopyTo( System.Span`1<T> )",
		"System.Private.CoreLib/System.Span`1.get_Empty()",
		"System.Private.CoreLib/System.Span`1.get_IsEmpty()",
		"System.Private.CoreLib/System.Span`1.get_Item( System.Int32 )",
		"System.Private.CoreLib/System.Span`1.get_Length()",
		"System.Private.CoreLib/System.Span`1.op_Equality( System.Span`1<T>, System.Span`1<T> )",
		"System.Private.CoreLib/System.Span`1.op_Implicit( System.ArraySegment`1<T> )",
		"System.Private.CoreLib/System.Span`1.op_Implicit( System.Span`1<T> )",
		"System.Private.CoreLib/System.Span`1.op_Implicit( T[] )",
		"System.Private.CoreLib/System.Span`1.op_Inequality( System.Span`1<T>, System.Span`1<T> )",
		"System.Private.CoreLib/System.Span`1/Enumerator",
		"System.Private.CoreLib/System.Span`1/Enumerator.MoveNext()",
		"System.Private.CoreLib/System.Span`1/Enumerator.get_Current()",

		"System.Private.CoreLib/System.ReadOnlySpan`1",
		"System.Private.CoreLib/System.ReadOnlySpan`1..ctor( T& )",
		"System.Private.CoreLib/System.ReadOnlySpan`1..ctor( T[] )",
		"System.Private.CoreLib/System.ReadOnlySpan`1..ctor( T[], System.Int32, System.Int32 )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.CastUp<TDerived>( System.ReadOnlySpan`1<TDerived> )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.CopyTo( System.Span`1<T> )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.Equals( System.Object )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.GetEnumerator()",
		"System.Private.CoreLib/System.ReadOnlySpan`1.GetHashCode()",
		"System.Private.CoreLib/System.ReadOnlySpan`1.GetPinnableReference()",
		"System.Private.CoreLib/System.ReadOnlySpan`1.Slice( System.Int32 )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.Slice( System.Int32, System.Int32 )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.ToArray()",
		"System.Private.CoreLib/System.ReadOnlySpan`1.ToString()",
		"System.Private.CoreLib/System.ReadOnlySpan`1.TryCopyTo( System.Span`1<T> )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.get_Empty()",
		"System.Private.CoreLib/System.ReadOnlySpan`1.get_IsEmpty()",
		"System.Private.CoreLib/System.ReadOnlySpan`1.get_Item( System.Int32 )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.get_Length()",
		"System.Private.CoreLib/System.ReadOnlySpan`1.op_Equality( System.ReadOnlySpan`1<T>, System.ReadOnlySpan`1<T> )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.op_Implicit( System.ArraySegment`1<T> )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.op_Implicit( T[] )",
		"System.Private.CoreLib/System.ReadOnlySpan`1.op_Inequality( System.ReadOnlySpan`1<T>, System.ReadOnlySpan`1<T> )",
		"System.Private.CoreLib/System.ReadOnlySpan`1/Enumerator",
		"System.Private.CoreLib/System.ReadOnlySpan`1/Enumerator.MoveNext()",
		"System.Private.CoreLib/System.ReadOnlySpan`1/Enumerator.get_Current()",

		// System.Memory<T> / ReadOnlyMemory<T> - bounded managed buffers without the scary parts
		"System.Private.CoreLib/System.Memory`1",
		"System.Private.CoreLib/System.Memory`1..ctor( T[] )",
		"System.Private.CoreLib/System.Memory`1..ctor( T[], System.Int32, System.Int32 )",
		"System.Private.CoreLib/System.Memory`1.CopyTo( System.Memory`1<T> )",
		"System.Private.CoreLib/System.Memory`1.Equals( System.Memory`1<T> )",
		"System.Private.CoreLib/System.Memory`1.Equals( System.Object )",
		"System.Private.CoreLib/System.Memory`1.GetHashCode()",
		// "System.Private.CoreLib/System.Memory`1.Pin()",
		"System.Private.CoreLib/System.Memory`1.Slice( System.Int32 )",
		"System.Private.CoreLib/System.Memory`1.Slice( System.Int32, System.Int32 )",
		"System.Private.CoreLib/System.Memory`1.ToArray()",
		"System.Private.CoreLib/System.Memory`1.ToString()",
		"System.Private.CoreLib/System.Memory`1.TryCopyTo( System.Memory`1<T> )",
		"System.Private.CoreLib/System.Memory`1.get_Empty()",
		"System.Private.CoreLib/System.Memory`1.get_IsEmpty()",
		"System.Private.CoreLib/System.Memory`1.get_Length()",
		"System.Private.CoreLib/System.Memory`1.get_Span()",
		"System.Private.CoreLib/System.Memory`1.op_Implicit( System.ArraySegment`1<T> )",
		"System.Private.CoreLib/System.Memory`1.op_Implicit( System.Memory`1<T> )",
		"System.Private.CoreLib/System.Memory`1.op_Implicit( T[] )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1",
		"System.Private.CoreLib/System.ReadOnlyMemory`1..ctor( T[] )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1..ctor( T[], System.Int32, System.Int32 )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.CopyTo( System.Memory`1<T> )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.Equals( System.Object )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.Equals( System.ReadOnlyMemory`1<T> )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.GetHashCode()",
		// "System.Private.CoreLib/System.ReadOnlyMemory`1.Pin()",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.Slice( System.Int32 )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.Slice( System.Int32, System.Int32 )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.ToArray()",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.ToString()",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.TryCopyTo( System.Memory`1<T> )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.get_Empty()",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.get_IsEmpty()",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.get_Length()",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.get_Span()",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.op_Implicit( System.ArraySegment`1<T> )",
		"System.Private.CoreLib/System.ReadOnlyMemory`1.op_Implicit( T[] )",

		"System.Private.CoreLib/System.Reflection.DefaultMemberAttribute*",

		"System.Private.CoreLib/System.Index*",
		"System.Private.CoreLib/System.Range*",
		"System.Private.CoreLib/System.Runtime.CompilerServices.RuntimeHelpers.GetSubArray*",

		"System.Text.Json/System.Text.Json.JsonNamingPolicy*",
		"System.Text.Json/System.Text.Json.JsonDocument*",
		"System.Text.Json/System.Text.Json.JsonDocumentOptions*",
		"System.Text.Json/System.Text.Json.JsonElement*",
		"System.Text.Json/System.Text.Json.JsonProperty*",
		"System.Text.Json/System.Text.Json.JsonValueKind*",
		"System.Text.Json/System.Text.Json.JsonCommentHandling*",
		"System.Text.Json/System.Text.Json.JsonEncodedText*",
		"System.Text.Json/System.Text.Json.JsonException*",
		"System.Text.Json/System.Text.Json.JsonTokenType*",
		"System.Text.Json/System.Text.Json.JsonReaderOptions*",
		"System.Text.Json/System.Text.Json.Utf8JsonReader*",
		"System.Text.Json/System.Text.Json.JsonSerializer*",
		"System.Text.Json/System.Text.Json.JsonSerializerDefaults*",
		"System.Text.Json/System.Text.Json.JsonSerializerOptions*",
		"System.Text.Json/System.Text.Json.JsonWriterOptions*",
		"System.Text.Json/System.Text.Json.Utf8JsonWriter*",
		"System.Text.Json/System.Text.Json.Nodes.JsonArray*",
		"System.Text.Json/System.Text.Json.Nodes.JsonNode*",
		"System.Text.Json/System.Text.Json.Nodes.JsonNodeOptions*",
		"System.Text.Json/System.Text.Json.Nodes.JsonObject*",
		"System.Text.Json/System.Text.Json.Nodes.JsonValue*",
		"System.Text.Json/System.Text.Json.Serialization.JsonAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonIgnoreCondition*",
		"System.Text.Json/System.Text.Json.Serialization.JsonKnownNamingPolicy*",
		"System.Text.Json/System.Text.Json.Serialization.JsonNumberHandling*",
		"System.Text.Json/System.Text.Json.Serialization.JsonSerializableAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonConstructorAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonConverterAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonDerivedTypeAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonExtensionDataAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonIgnoreAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonIncludeAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonNumberHandlingAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonPolymorphicAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonPropertyNameAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonRequiredAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.JsonPropertyOrderAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.IJsonOnDeserialized*",
		"System.Text.Json/System.Text.Json.Serialization.IJsonOnDeserializing*",
		"System.Text.Json/System.Text.Json.Serialization.IJsonOnSerialized*",
		"System.Text.Json/System.Text.Json.Serialization.IJsonOnSerializing*",
		"System.Text.Json/System.Text.Json.Serialization.JsonUnknownDerivedTypeHandling*",
		"System.Text.Json/System.Text.Json.Serialization.JsonConverterFactory*",
		"System.Text.Json/System.Text.Json.Serialization.JsonConverter*",
		"System.Text.Json/System.Text.Json.Serialization.JsonStringEnumConverter*",
		"System.Text.Json/System.Text.Json.Serialization.JsonStringEnumMemberNameAttribute*",
		"System.Text.Json/System.Text.Json.Serialization.ReferenceHandler*",
		"System.Text.Json/System.Text.Json.Serialization.ReferenceResolver*",

		"System.Private.CoreLib/System.BitConverter*",
		"System.Private.CoreLib/System.Convert*",

		"System.IO.Compression/System.IO.Compression.DeflateStream*",
		"System.IO.Compression/System.IO.Compression.GZipStream*",
		"System.IO.Compression/System.IO.Compression.CompressionMode",
		"System.IO.Compression/System.IO.Compression.CompressionLevel",
		"System.IO.Compression/System.IO.Compression.ZipArchive*",
		"System.IO.Compression/System.IO.Compression.ZipArchiveEntry*",
		"System.IO.Compression/System.IO.Compression.ZipArchiveMode",
		// Packages create the Safe* versions, which never leave zlib holding a pointer into the caller's buffer
		"!System.IO.Compression/System.IO.Compression.DeflateStream..ctor*",
		"!System.IO.Compression/System.IO.Compression.GZipStream..ctor*",
		"!System.IO.Compression/System.IO.Compression.ZipArchive..ctor*",
		"!System.IO.Compression/System.IO.Compression.ZipArchive.CreateAsync*",
		"!System.IO.Compression/System.IO.Compression.ZipArchiveEntry.Open*",

		"System.Private.CoreLib/System.Net.WebUtility*",
		"System.Private.Uri/System.Uri*",
		// A registered parser is called for every Uri the process parses from then on
		"!System.Private.Uri/System.UriParser.Register(*",

		"System.Threading.Channels/System.Threading.Channels.*",
		"System.ComponentModel.Primitives/System.ComponentModel.*",

		// avoid DataAnnotations.CompareAttribute - it has magic sauce that allows a property access
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.DisplayAttribute",
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.ValidationAttribute",
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.RequiredAttribute",
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.RegularExpressionAttribute",
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.RangeAttribute",
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.MaxLengthAttribute",
		// Named arguments; the resource setters make validation read a static property by name
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.ValidationAttribute.set_ErrorMessage( System.String )",
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.DisplayAttribute.set_*",
		"!System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.DisplayAttribute.set_ResourceType(*",
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.RequiredAttribute.set_AllowEmptyStrings( System.Boolean )",
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.RangeAttribute.set_*",
		"System.ComponentModel.Annotations/System.ComponentModel.DataAnnotations.RegularExpressionAttribute.set_MatchTimeoutInMilliseconds( System.Int32 )",

		"System.Private.CoreLib/System.EventArgs*",
		"System.Private.CoreLib/System.EventHandler*",


		"System.Web.HttpUtility/System.Web.HttpUtility*",
		"System.Collections.Specialized/System.Collections.Specialized.*",
		"System.Private.CoreLib/System.Runtime.CompilerServices.FormattableStringFactory*",
		"System.Private.CoreLib/System.FormattableString*",

		"System.Private.CoreLib/System.IO.StreamReader",
		"System.Private.CoreLib/System.IO.StreamReader.Close()",
		"System.Private.CoreLib/System.IO.StreamReader.Peek*",
		"System.Private.CoreLib/System.IO.StreamReader.Read*",
		"System.Private.CoreLib/System.IO.StreamReader.get_*",
		// Packages create SafeStreamReader, and EndOfStream fills the buffer outside its lock
		"!System.Private.CoreLib/System.IO.StreamReader..ctor*",
		"!System.Private.CoreLib/System.IO.StreamReader.get_EndOfStream*",

		"System.Private.CoreLib/System.IO.TextReader*",

		"System.Private.CoreLib/System.IO.TextWriter*",

		"System.Private.CoreLib/System.Buffers.Binary.BinaryPrimitives*",

		"System.Private.CoreLib/System.Buffer.BlockCopy( System.Array, System.Int32, System.Array, System.Int32, System.Int32 )",
		"System.Private.CoreLib/System.Buffer.ByteLength( System.Array )",
		"System.Private.CoreLib/System.Buffer.GetByte( System.Array, System.Int32 )",
		"System.Private.CoreLib/System.Buffer.SetByte( System.Array, System.Int32, System.Byte )",

		"System.Private.CoreLib/System.WeakReference*",
		"System.Private.CoreLib/System.Runtime.CompilerServices.ConditionalWeakTable*",

		"System.Private.CoreLib/System.ValueType*",
		"System.Private.CoreLib/System.IConvertible*",
		"System.Private.CoreLib/System.IParsable*",

		"System.Private.CoreLib/System.TimeZoneInfo*",

		// Being a bit selective since there's some per machine stuff dotted around, this is plenty
		"System.Security.Cryptography/System.Security.Cryptography.HashAlgorithm*",
		"System.Security.Cryptography/System.Security.Cryptography.MD5*",
		"System.Security.Cryptography/System.Security.Cryptography.SHA1*",
		"System.Security.Cryptography/System.Security.Cryptography.SHA256*",
		"System.Security.Cryptography/System.Security.Cryptography.SHA512*",

		// Types required for HTTP usage
		"System.Net.Http/System.Net.Http.HttpRequestException*",
		"System.Net.Http/System.Net.Http.HttpResponseMessage*",
		"System.Net.Http/System.Net.Http.HttpContent*",
		"System.Net.Http/System.Net.Http.ByteArrayContent*",
		"System.Net.Http/System.Net.Http.StringContent*",
		"System.Net.Http/System.Net.Http.FormUrlEncodedContent*",
		"System.Net.Http/System.Net.Http.StreamContent*",
		"System.Net.Http/System.Net.Http.MultipartContent*",
		"System.Net.Http/System.Net.Http.Headers.HttpHeaders*",
		"System.Net.Http/System.Net.Http.Headers.HttpContentHeaders*",
		"System.Net.Http/System.Net.Http.Headers.HttpResponseHeaders*",
		"System.Net.Http.Json/System.Net.Http.Json.JsonContent*",
		"System.Net.Http.Json/System.Net.Http.Json.HttpContentJsonExtensions.*",
		"!System.Net.Http.Json/System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsAsyncEnumerable*", // non UTF-8 content is decoded by a transcoding stream the enumerator drives
		"System.Net.Primitives/System.Net.HttpStatusCode",

		"System.Collections.Concurrent/System.Collections.Concurrent.ConcurrentBag*",
		"System.Private.CoreLib/System.Collections.Concurrent.ConcurrentDictionary*",
		"System.Collections.Concurrent/System.Collections.Concurrent.BlockingCollection*",

		"System.ObjectModel/System.ComponentModel.INotifyPropertyChanged*",
		"System.ObjectModel/System.ComponentModel.PropertyChangedEventArgs*",
		"System.ObjectModel/System.ComponentModel.PropertyChangedEventHandler*",

		// Metadata attributes added by the compiler, or emitted into the compiler-extra tree by
		// Compiler.GetGeneratedCode. They do nothing at runtime. Must cover everything that tree
		// emits - it gets the same gate as user code.
		"System.Private.CoreLib/System.Reflection.AssemblyFileVersionAttribute*",
		"System.Private.CoreLib/System.Reflection.AssemblyVersionAttribute*",
		"System.Private.CoreLib/System.Reflection.AssemblyMetadataAttribute*",
		"System.Private.CoreLib/System.Runtime.CompilerServices.RuntimeCompatibilityAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.CompilationRelaxationsAttribute",
		"System.Private.CoreLib/System.Runtime.Versioning.TargetFrameworkAttribute*",
		"System.Private.CoreLib/System.Diagnostics.DebuggableAttribute",
		"System.Private.CoreLib/System.Diagnostics.DebuggableAttribute/DebuggingModes*",

		// Sometimes manually specified in AssemblyInfo.cs - somewhat useful and harmless
		"System.Private.CoreLib/System.Runtime.InteropServices.GuidAttribute",
		"System.Private.CoreLib/System.Runtime.InteropServices.ComVisibleAttribute",
		"System.Private.CoreLib/System.Runtime.CompilerServices.InternalsVisibleToAttribute",

		// This is all fine
		"System.Private.CoreLib/System.Diagnostics.CodeAnalysis.*",

		"System.Private.CoreLib/System.Runtime.InteropServices.CollectionsMarshal.AsSpan<T>( System.Collections.Generic.List`1<T> )",
		"System.Private.CoreLib/System.Runtime.InteropServices.CollectionsMarshal.SetCount<T>( System.Collections.Generic.List`1<T>, System.Int32 )",

		// By documentation these should be safe with an unmanaged constraint, but the implementation has poor runtime checks.
		// "System.Private.CoreLib/System.Runtime.InteropServices.MemoryMarshal.Cast<TFrom,TTo>( System.Span`1<TFrom> )",
		// "System.Private.CoreLib/System.Runtime.InteropServices.MemoryMarshal.Cast<TFrom,TTo>( System.ReadOnlySpan`1<TFrom> )",
		// "System.Private.CoreLib/System.Runtime.InteropServices.MemoryMarshal.AsBytes<T>( System.Span`1<T> )",
		// "System.Private.CoreLib/System.Runtime.InteropServices.MemoryMarshal.AsBytes<T>( System.ReadOnlySpan`1<T> )",

		"System.Private.CoreLib/System.ParamArrayAttribute",

		"System.Private.CoreLib/System.Base64FormattingOptions*"

		// ExtensionMarkerAttribute / ParamCollectionAttribute are hard blocked in Rules - an allow
		// entry here would have no effect.
	};
}
