using Sandbox.Internal;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.IO;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Http;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading.Tasks;
using System.Threading;

namespace Sandbox;

/// <summary>
/// The explicit framework whitelist shared by script binding and editor discovery.
/// </summary>
internal static class ScriptFrameworkApi
{
	private static readonly FrozenDictionary<Type, ImmutableArray<MemberInfo>> contracts;

	internal static ImmutableArray<Type> CallbackTypes { get; } =
	[
		typeof( Action ),
		typeof( Action<> ),
		typeof( Action<,> ),
		typeof( Action<,,> ),
		typeof( Func<> ),
		typeof( Func<,> ),
		typeof( Func<,,> ),
		typeof( Func<,,,> ),
		typeof( Predicate<> ),
		typeof( Comparison<> ),
	];

	internal static ImmutableArray<Type> Types { get; }

	static ScriptFrameworkApi()
	{
		var catalog = new CatalogBuilder();

		catalog.For( typeof( Stream ) )
			.Method( "ReadAsync", typeof( Memory<byte> ), typeof( CancellationToken ) )
			.Method( "WriteAsync", typeof( ReadOnlyMemory<byte> ), typeof( CancellationToken ) )
			.ScopedMethod( "ReadExactly", typeof( Span<byte> ) )
			.Method( "ReadExactly", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "ReadExactlyAsync", typeof( Memory<byte> ), typeof( CancellationToken ) )
			.Method( "ReadExactlyAsync", typeof( byte[] ), typeof( int ), typeof( int ), typeof( CancellationToken ) )
			.Method( "ReadAsync", typeof( byte[] ), typeof( int ), typeof( int ), typeof( CancellationToken ) )
			.Method( "WriteAsync", typeof( byte[] ), typeof( int ), typeof( int ), typeof( CancellationToken ) )
			.Method( "CopyToAsync", typeof( Stream ), typeof( CancellationToken ) )
			.Method( "CopyToAsync", typeof( Stream ), typeof( int ), typeof( CancellationToken ) )
			.Method( "FlushAsync", typeof( CancellationToken ) )
			.Property( "CanRead" )
			.Property( "CanWrite" )
			.Property( "CanSeek" )
			.Property( "Length" )
			.Property( "Position" )
			.ScopedMethod( "Read", typeof( Span<byte> ) )
			.ScopedMethod( "Write", typeof( ReadOnlySpan<byte> ) )
			.Method( "Read", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "Write", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "ReadByte" )
			.Method( "WriteByte", typeof( byte ) )
			.Method( "Seek", typeof( long ), typeof( SeekOrigin ) )
			.Method( "SetLength", typeof( long ) )
			.Method( "CopyTo", typeof( Stream ) )
			.Method( "CopyTo", typeof( Stream ), typeof( int ) )
			.Method( "Flush" )
			.Method( "ReadAsync", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "WriteAsync", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "CopyToAsync", typeof( Stream ) )
			.Method( "FlushAsync" )
			.Method( "Close" )
			.Method( "Dispose" );

		catalog.For( typeof( MemoryStream ) )
			.Constructor()
			.Constructor( typeof( int ) )
			.Constructor( typeof( byte[] ) )
			.Constructor( typeof( byte[] ), typeof( bool ) )
			.Constructor( typeof( byte[] ), typeof( int ), typeof( int ) )
			.Constructor( typeof( byte[] ), typeof( int ), typeof( int ), typeof( bool ) )
			.Method( "ToArray" )
			.Method( "WriteTo", typeof( Stream ) );

		catalog.For( typeof( SeekOrigin ) )
			.Field( "Begin" )
			.Field( "Current" )
			.Field( "End" );

		catalog.For( typeof( FileMode ) )
			.Field( "CreateNew" )
			.Field( "Create" )
			.Field( "Open" )
			.Field( "OpenOrCreate" )
			.Field( "Truncate" )
			.Field( "Append" );

		catalog.For( typeof( Encoding ) )
			.Property( "UTF8" )
			.Property( "ASCII" )
			.Property( "Unicode" )
			.Property( "BigEndianUnicode" )
			.Property( "UTF32" )
			.Property( "Latin1" )
			.Property( "WebName" )
			.Property( "CodePage" )
			.Method( "GetBytes", typeof( string ) )
			.Method( "GetBytes", typeof( char[] ) )
			.Method( "GetBytes", typeof( string ), typeof( int ), typeof( int ), typeof( byte[] ), typeof( int ) )
			.ScopedMethod( "GetString", typeof( ReadOnlySpan<byte> ) )
			.Method( "GetString", typeof( byte[] ) )
			.Method( "GetString", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "GetByteCount", typeof( string ) )
			.Method( "GetCharCount", typeof( byte[] ) )
			.Method( "GetChars", typeof( byte[] ) );

		catalog.For( typeof( ZipArchive ) )
			.Method( "CreateEntry", typeof( string ), typeof( CompressionLevel ) )
			.Property( "Entries" )
			.Property( "Mode" )
			.Method( "GetEntry", typeof( string ) )
			.Method( "CreateEntry", typeof( string ) )
			.Method( "Dispose" );

		catalog.For( typeof( SafeZipArchive ), exposeName: false )
			.Constructor( typeof( Stream ) )
			.Constructor( typeof( Stream ), typeof( ZipArchiveMode ) )
			.Constructor( typeof( Stream ), typeof( ZipArchiveMode ), typeof( bool ) )
			.Constructor( typeof( Stream ), typeof( ZipArchiveMode ), typeof( bool ), typeof( Encoding ) );

		catalog.For( typeof( ZipArchiveEntry ) )
			.Property( "LastWriteTime" )
			.Property( "Name" )
			.Property( "FullName" )
			.Property( "Length" )
			.Property( "CompressedLength" )
			.Method( "Delete" );

		catalog.For( typeof( ScriptZipExtensions ), exposeName: false )
			.Method( "Open", typeof( ZipArchiveEntry ) );

		var source = typeof( IEnumerable<> ).MakeGenericType( Type.MakeGenericMethodParameter( 0 ) );
		catalog.For( typeof( Internal.Scripting.ScriptLinqExtensions ), exposeName: false )
			.GenericMethod( "Concat", source, source )
			.GenericMethod( "SelectMany", 2, source, typeof( Func<,> ).MakeGenericType( Type.MakeGenericMethodParameter( 0 ), typeof( IEnumerable<> ).MakeGenericType( Type.MakeGenericMethodParameter( 1 ) ) ) )
			.GenericMethod( "OfType", typeof( System.Collections.IEnumerable ) );

		catalog.For( typeof( ZipArchiveMode ) )
			.Field( "Read" )
			.Field( "Create" )
			.Field( "Update" );

		catalog.For( typeof( ReadOnlyCollection<ZipArchiveEntry> ), exposeName: false )
			.Property( "Count" )
			.Property( "Item", typeof( int ) );

		catalog.For( typeof( JsonSerializer ) )
			.GenericMethod( "SerializeToElement", Type.MakeGenericMethodParameter( 0 ), typeof( JsonSerializerOptions ) )
			.GenericMethod( "SerializeToNode", Type.MakeGenericMethodParameter( 0 ), typeof( JsonSerializerOptions ) )
			.GenericMethod( "Deserialize", typeof( JsonElement ), typeof( JsonSerializerOptions ) )
			.GenericMethod( "Deserialize", typeof( System.Text.Json.Nodes.JsonNode ), typeof( JsonSerializerOptions ) )
			.GenericMethod( "SerializeAsync", typeof( System.IO.Stream ), Type.MakeGenericMethodParameter( 0 ), typeof( JsonSerializerOptions ), typeof( System.Threading.CancellationToken ) )
			.GenericMethod( "DeserializeAsync", typeof( System.IO.Stream ), typeof( JsonSerializerOptions ), typeof( System.Threading.CancellationToken ) )
			.ScopedGenericMethod( "Deserialize", typeof( ReadOnlySpan<byte> ), typeof( JsonSerializerOptions ) )
			.GenericMethod( "Serialize", typeof( System.IO.Stream ), Type.MakeGenericMethodParameter( 0 ), typeof( JsonSerializerOptions ) )
			.GenericMethod( "Deserialize", typeof( System.IO.Stream ), typeof( JsonSerializerOptions ) )
			.GenericMethod( "Serialize", Type.MakeGenericMethodParameter( 0 ), typeof( JsonSerializerOptions ) )
			.GenericMethod( "Deserialize", typeof( string ), typeof( JsonSerializerOptions ) )
			.GenericMethod( "SerializeToUtf8Bytes", Type.MakeGenericMethodParameter( 0 ), typeof( JsonSerializerOptions ) );

		catalog.For( typeof( JsonSerializerOptions ) )
			.Property( "NumberHandling" )
			.Property( "DefaultIgnoreCondition" )
			.Property( "AllowTrailingCommas" )
			.Property( "ReadCommentHandling" )
			.Property( "Converters" )
			.Property( "PropertyNamingPolicy" )
			.Constructor()
			.Property( "WriteIndented" )
			.Property( "PropertyNameCaseInsensitive" )
			.Property( "MaxDepth" );

		catalog.For( typeof( JsonNamingPolicy ) )
			.Property( "CamelCase" )
			.Method( "ConvertName", typeof( string ) );

		catalog.For( typeof( JsonPropertyNameAttribute ) )
			.Constructor( typeof( string ) )
			.Property( "Name" );

		catalog.For( typeof( JsonIgnoreAttribute ) )
			.Constructor()
			.Property( "Condition" );

		catalog.For( typeof( JsonIgnoreCondition ) )
			.Field( "Never" )
			.Field( "Always" )
			.Field( "WhenWritingDefault" )
			.Field( "WhenWritingNull" );

		catalog.For( typeof( JsonIncludeAttribute ) )
			.Constructor();

		catalog.For( typeof( JsonRequiredAttribute ) )
			.Constructor();

		catalog.For( typeof( JsonStringEnumConverter<> ) )
			.Constructor()
			.Constructor( typeof( JsonNamingPolicy ), typeof( bool ) );

		catalog.For( typeof( JsonCommentHandling ) )
			.Field( "Disallow" )
			.Field( "Skip" );

		catalog.For( typeof( JsonNumberHandling ) )
			.Field( "Strict" )
			.Field( "AllowReadingFromString" )
			.Field( "WriteAsString" );

		catalog.For( typeof( JsonConstructorAttribute ) )
			.Constructor();

		catalog.For( typeof( BitConverter ) )
			.Field( "IsLittleEndian" )
			.Method( "GetBytes", typeof( bool ) )
			.Method( "GetBytes", typeof( char ) )
			.Method( "GetBytes", typeof( short ) )
			.Method( "GetBytes", typeof( ushort ) )
			.Method( "GetBytes", typeof( int ) )
			.Method( "GetBytes", typeof( uint ) )
			.Method( "GetBytes", typeof( long ) )
			.Method( "GetBytes", typeof( ulong ) )
			.Method( "GetBytes", typeof( float ) )
			.Method( "GetBytes", typeof( double ) )
			.Method( "ToBoolean", typeof( byte[] ), typeof( int ) )
			.Method( "ToChar", typeof( byte[] ), typeof( int ) )
			.Method( "ToInt16", typeof( byte[] ), typeof( int ) )
			.Method( "ToUInt16", typeof( byte[] ), typeof( int ) )
			.Method( "ToInt32", typeof( byte[] ), typeof( int ) )
			.Method( "ToUInt32", typeof( byte[] ), typeof( int ) )
			.Method( "ToInt64", typeof( byte[] ), typeof( int ) )
			.Method( "ToUInt64", typeof( byte[] ), typeof( int ) )
			.Method( "ToSingle", typeof( byte[] ), typeof( int ) )
			.Method( "ToDouble", typeof( byte[] ), typeof( int ) )
			.Method( "ToString", typeof( byte[] ) )
			.Method( "ToString", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "SingleToInt32Bits", typeof( float ) )
			.Method( "Int32BitsToSingle", typeof( int ) )
			.Method( "DoubleToInt64Bits", typeof( double ) )
			.Method( "Int64BitsToDouble", typeof( long ) );

		catalog.For( typeof( System.IO.Path ) )
			.Field( "DirectorySeparatorChar" )
			.Field( "AltDirectorySeparatorChar" )
			.Method( "Combine", typeof( string ), typeof( string ) )
			.Method( "Combine", typeof( string ), typeof( string ), typeof( string ) )
			.Method( "Combine", typeof( string ), typeof( string ), typeof( string ), typeof( string ) )
			.Method( "Combine", typeof( string[] ) )
			.Method( "Join", typeof( string ), typeof( string ) )
			.Method( "GetDirectoryName", typeof( string ) )
			.Method( "GetFileName", typeof( string ) )
			.Method( "GetFileNameWithoutExtension", typeof( string ) )
			.Method( "GetExtension", typeof( string ) )
			.Method( "HasExtension", typeof( string ) )
			.Method( "ChangeExtension", typeof( string ), typeof( string ) )
			.Method( "IsPathRooted", typeof( string ) )
			.Method( "EndsInDirectorySeparator", typeof( string ) )
			.Method( "TrimEndingDirectorySeparator", typeof( string ) )
			.Method( "GetRelativePath", typeof( string ), typeof( string ) );

		catalog.For( typeof( BinaryReader ) )
			.Method( "Read7BitEncodedInt" )
			.Method( "Read7BitEncodedInt64" )
			.Property( "BaseStream" )
			.Method( "ReadBoolean" )
			.Method( "ReadByte" )
			.Method( "ReadSByte" )
			.Method( "ReadChar" )
			.Method( "ReadChars", typeof( int ) )
			.Method( "ReadBytes", typeof( int ) )
			.Method( "ReadInt16" )
			.Method( "ReadUInt16" )
			.Method( "ReadInt32" )
			.Method( "ReadUInt32" )
			.Method( "ReadInt64" )
			.Method( "ReadUInt64" )
			.Method( "ReadSingle" )
			.Method( "ReadDouble" )
			.Method( "ReadDecimal" )
			.Method( "ReadString" )
			.Method( "Read", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "Read", typeof( char[] ), typeof( int ), typeof( int ) )
			.Method( "Close" )
			.Method( "Dispose" );

		catalog.For( typeof( SafeBinaryReader ), exposeName: false )
			.Constructor( typeof( Stream ) )
			.Constructor( typeof( Stream ), typeof( Encoding ) )
			.Constructor( typeof( Stream ), typeof( Encoding ), typeof( bool ) );

		catalog.For( typeof( BinaryWriter ) )
			.Method( "Write7BitEncodedInt", typeof( int ) )
			.Method( "Write7BitEncodedInt64", typeof( long ) )
			.Constructor( typeof( Stream ) )
			.Constructor( typeof( Stream ), typeof( Encoding ) )
			.Constructor( typeof( Stream ), typeof( Encoding ), typeof( bool ) )
			.Property( "BaseStream" )
			.Method( "Write", typeof( bool ) )
			.Method( "Write", typeof( byte ) )
			.Method( "Write", typeof( sbyte ) )
			.Method( "Write", typeof( char ) )
			.Method( "Write", typeof( char[] ) )
			.Method( "Write", typeof( byte[] ) )
			.Method( "Write", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "Write", typeof( short ) )
			.Method( "Write", typeof( ushort ) )
			.Method( "Write", typeof( int ) )
			.Method( "Write", typeof( uint ) )
			.Method( "Write", typeof( long ) )
			.Method( "Write", typeof( ulong ) )
			.Method( "Write", typeof( float ) )
			.Method( "Write", typeof( double ) )
			.Method( "Write", typeof( decimal ) )
			.Method( "Write", typeof( string ) )
			.Method( "Flush" )
			.Method( "Close" )
			.Method( "Dispose" );

		catalog.For( typeof( StringComparer ) )
			.Property( "Ordinal" )
			.Property( "OrdinalIgnoreCase" )
			.Property( "InvariantCulture" )
			.Property( "InvariantCultureIgnoreCase" )
			.Property( "CurrentCulture" )
			.Property( "CurrentCultureIgnoreCase" )
			.Method( "Compare", typeof( string ), typeof( string ) )
			.Method( "Equals", typeof( string ), typeof( string ) )
			.Method( "GetHashCode", typeof( string ) );

		catalog.For( typeof( Convert ) )
			.Method( "ToBoolean", typeof( string ) )
			.Method( "ToInt32", typeof( string ) )
			.Method( "ToInt32", typeof( string ), typeof( IFormatProvider ) )
			.Method( "ToInt64", typeof( string ) )
			.Method( "ToInt64", typeof( string ), typeof( IFormatProvider ) )
			.Method( "ToDouble", typeof( string ) )
			.Method( "ToDouble", typeof( string ), typeof( IFormatProvider ) )
			.Method( "ToByte", typeof( string ), typeof( int ) )
			.Method( "ToInt16", typeof( string ), typeof( int ) )
			.Method( "ToUInt16", typeof( string ), typeof( int ) )
			.Method( "ToInt32", typeof( string ), typeof( int ) )
			.Method( "ToUInt32", typeof( string ), typeof( int ) )
			.Method( "ToInt64", typeof( string ), typeof( int ) )
			.Method( "ToUInt64", typeof( string ), typeof( int ) )
			.Method( "ToString", typeof( byte ), typeof( int ) )
			.Method( "ToString", typeof( short ), typeof( int ) )
			.Method( "ToString", typeof( int ), typeof( int ) )
			.Method( "ToString", typeof( long ), typeof( int ) )
			.Method( "ToBase64String", typeof( byte[] ) )
			.Method( "ToBase64String", typeof( byte[] ), typeof( int ), typeof( int ) )
			.ScopedMethod( "TryFromBase64String", typeof( string ), typeof( Span<byte> ), typeof( int ).MakeByRefType() )
			.Method( "FromBase64String", typeof( string ) )
			.Method( "ToHexString", typeof( byte[] ) )
			.Method( "ToHexString", typeof( byte[] ), typeof( int ), typeof( int ) )
			.Method( "FromHexString", typeof( string ) );

		catalog.For( typeof( JsonDocument ) )
			.Method( "Parse", typeof( System.IO.Stream ), typeof( JsonDocumentOptions ) )
			.Method( "ParseAsync", typeof( System.IO.Stream ), typeof( JsonDocumentOptions ), typeof( System.Threading.CancellationToken ) )
			.Method( "Parse", typeof( string ), typeof( JsonDocumentOptions ) )
			.Method( "Dispose" )
			.Property( "RootElement" );

		catalog.For( typeof( JsonDocumentOptions ) )
			.Property( "MaxDepth" )
			.Property( "AllowTrailingCommas" );

		catalog.For( typeof( JsonElement ) )
			.Method( "GetGuid" )
			.Method( "GetDateTime" )
			.Method( "GetDateTimeOffset" )
			.Method( "TryGetGuid", typeof( Guid ).MakeByRefType() )
			.Method( "TryGetDateTime", typeof( DateTime ).MakeByRefType() )
			.Method( "TryGetDateTimeOffset", typeof( DateTimeOffset ).MakeByRefType() )
			.Method( "TryGetProperty", typeof( string ), typeof( JsonElement ).MakeByRefType() )
			.Method( "TryGetInt32", typeof( int ).MakeByRefType() )
			.Method( "TryGetInt64", typeof( long ).MakeByRefType() )
			.Method( "TryGetDouble", typeof( double ).MakeByRefType() )
			.Property( "ValueKind" )
			.Property( "Item", typeof( int ) )
			.Method( "GetProperty", typeof( string ) )
			.Method( "GetArrayLength" )
			.Method( "GetString" )
			.Method( "GetBoolean" )
			.Method( "GetInt32" )
			.Method( "GetInt64" )
			.Method( "GetUInt32" )
			.Method( "GetDouble" )
			.Method( "GetDecimal" )
			.Method( "GetRawText" )
			.Method( "Clone" )
			.Method( "EnumerateArray" )
			.Method( "EnumerateObject" );

		catalog.For( typeof( JsonElement.ArrayEnumerator ) )
			.Property( "Current" )
			.Method( "MoveNext" )
			.Method( "Dispose" )
			.Method( "GetEnumerator" );

		catalog.For( typeof( JsonElement.ObjectEnumerator ) )
			.Property( "Current" )
			.Method( "MoveNext" )
			.Method( "Dispose" )
			.Method( "GetEnumerator" );

		catalog.For( typeof( JsonProperty ) )
			.Property( "Name" )
			.Property( "Value" )
			.Method( "NameEquals", typeof( string ) );

		catalog.For( typeof( JsonValueKind ) )
			.Field( "Undefined" )
			.Field( "Object" )
			.Field( "Array" )
			.Field( "String" )
			.Field( "Number" )
			.Field( "True" )
			.Field( "False" )
			.Field( "Null" );

		catalog.For( typeof( Queue<> ) )
			.Method( "TryDequeue", typeof( Queue<> ).GetGenericArguments()[0].MakeByRefType() )
			.Method( "TryPeek", typeof( Queue<> ).GetGenericArguments()[0].MakeByRefType() )
			.Constructor()
			.Constructor( typeof( int ) )
			.Property( "Count" )
			.Method( "Enqueue", typeof( Queue<> ).GetGenericArguments()[0] )
			.Method( "Dequeue" )
			.Method( "Peek" )
			.Method( "Clear" )
			.Method( "Contains", typeof( Queue<> ).GetGenericArguments()[0] )
			.Method( "ToArray" );

		catalog.For( typeof( Stack<> ) )
			.Method( "TryPop", typeof( Stack<> ).GetGenericArguments()[0].MakeByRefType() )
			.Method( "TryPeek", typeof( Stack<> ).GetGenericArguments()[0].MakeByRefType() )
			.Constructor()
			.Constructor( typeof( int ) )
			.Property( "Count" )
			.Method( "Push", typeof( Stack<> ).GetGenericArguments()[0] )
			.Method( "Pop" )
			.Method( "Peek" )
			.Method( "Clear" )
			.Method( "Contains", typeof( Stack<> ).GetGenericArguments()[0] )
			.Method( "ToArray" );

		catalog.For( typeof( Array ) )
			.GenericMethod( "Empty" )
			.GenericMethod( "Resize", Type.MakeGenericMethodParameter( 0 ).MakeArrayType().MakeByRefType(), typeof( int ) )
			.Method( "Copy", typeof( Array ), typeof( Array ), typeof( int ) )
			.Method( "Copy", typeof( Array ), typeof( int ), typeof( Array ), typeof( int ), typeof( int ) )
			.Method( "Clear", typeof( Array ) )
			.Method( "Clear", typeof( Array ), typeof( int ), typeof( int ) )
			.Method( "IndexOf", typeof( Array ), typeof( object ) )
			.Method( "IndexOf", typeof( Array ), typeof( object ), typeof( int ) )
			.Method( "Reverse", typeof( Array ) )
			.Method( "Reverse", typeof( Array ), typeof( int ), typeof( int ) )
			.Method( "Sort", typeof( Array ) )
			.Method( "Sort", typeof( Array ), typeof( int ), typeof( int ) )
			.GenericMethod( "Fill", Type.MakeGenericMethodParameter( 0 ).MakeArrayType(), Type.MakeGenericMethodParameter( 0 ) )
			.GenericMethod( "Fill", Type.MakeGenericMethodParameter( 0 ).MakeArrayType(), Type.MakeGenericMethodParameter( 0 ), typeof( int ), typeof( int ) )
			.GenericMethod( "IndexOf", Type.MakeGenericMethodParameter( 0 ).MakeArrayType(), Type.MakeGenericMethodParameter( 0 ) )
			.GenericMethod( "Reverse", Type.MakeGenericMethodParameter( 0 ).MakeArrayType() )
			.GenericMethod( "Sort", Type.MakeGenericMethodParameter( 0 ).MakeArrayType() );

		catalog.For( typeof( HttpResponseMessage ) )
			.Constructor()
			.Constructor( typeof( HttpStatusCode ) )
			.Property( "StatusCode" )
			.Property( "IsSuccessStatusCode" )
			.Property( "ReasonPhrase" )
			.Property( "Content" )
			.Property( "Headers" )
			.Method( "EnsureSuccessStatusCode" )
			.Method( "Dispose" );

		catalog.For( typeof( HttpContent ) )
			.Method( "CopyToAsync", typeof( System.IO.Stream ) )
			.Method( "CopyToAsync", typeof( System.IO.Stream ), typeof( CancellationToken ) )
			.Method( "ReadAsStringAsync", typeof( CancellationToken ) )
			.Method( "ReadAsByteArrayAsync", typeof( CancellationToken ) )
			.Method( "ReadAsStreamAsync", typeof( CancellationToken ) )
			.Property( "Headers" )
			.Method( "ReadAsStringAsync" )
			.Method( "ReadAsByteArrayAsync" )
			.Method( "ReadAsStreamAsync" )
			.Method( "Dispose" );

		catalog.For( typeof( StringContent ) )
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Encoding ) )
			.Constructor( typeof( string ), typeof( Encoding ), typeof( string ) );

		catalog.For( typeof( ByteArrayContent ) )
			.Constructor( typeof( byte[] ) )
			.Constructor( typeof( byte[] ), typeof( int ), typeof( int ) );

		catalog.For( typeof( HttpHeaders ) )
			.Method( "TryGetValues", typeof( string ), typeof( IEnumerable<string> ).MakeByRefType() )
			.Method( "Contains", typeof( string ) )
			.Method( "GetValues", typeof( string ) )
			.Method( "Add", typeof( string ), typeof( string ) )
			.Method( "Remove", typeof( string ) )
			.Method( "Clear" );

		catalog.For( typeof( HttpResponseHeaders ) );

		catalog.For( typeof( HttpContentHeaders ) )
			.Property( "ContentLength" );

		catalog.For( typeof( HttpStatusCode ) )
			.Field( "OK" )
			.Field( "Created" )
			.Field( "Accepted" )
			.Field( "NoContent" )
			.Field( "MovedPermanently" )
			.Field( "Found" )
			.Field( "NotModified" )
			.Field( "BadRequest" )
			.Field( "Unauthorized" )
			.Field( "Forbidden" )
			.Field( "NotFound" )
			.Field( "Conflict" )
			.Field( "TooManyRequests" )
			.Field( "InternalServerError" )
			.Field( "BadGateway" )
			.Field( "ServiceUnavailable" )
			.Field( "GatewayTimeout" );

		catalog.For( typeof( JsonContent ) )
			.GenericMethod( "Create", Type.MakeGenericMethodParameter( 0 ), typeof( MediaTypeHeaderValue ), typeof( JsonSerializerOptions ) );

		catalog.For( typeof( HttpContentJsonExtensions ) )
			.GenericMethod( "ReadFromJsonAsync", typeof( HttpContent ), typeof( CancellationToken ) )
			.GenericMethod( "ReadFromJsonAsync", typeof( HttpContent ), typeof( JsonSerializerOptions ), typeof( CancellationToken ) );

		catalog.For( typeof( FormUrlEncodedContent ) )
			.Constructor( typeof( IEnumerable<KeyValuePair<string, string>> ) );

		catalog.For( typeof( StreamContent ) )
			.Constructor( typeof( System.IO.Stream ) )
			.Constructor( typeof( System.IO.Stream ), typeof( int ) );

		catalog.For( typeof( MultipartContent ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( string ) )
			.Method( "Add", typeof( HttpContent ) );

		catalog.For( typeof( HttpRequestException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) )
			.Constructor( typeof( string ), typeof( Exception ), typeof( HttpStatusCode? ) )
			.Property( "StatusCode" );

		catalog.For( typeof( TimeSpan ) )
			.Constructor( typeof( long ) )
			.Constructor( typeof( int ), typeof( int ), typeof( int ) )
			.Constructor( typeof( int ), typeof( int ), typeof( int ), typeof( int ) )
			.Constructor( typeof( int ), typeof( int ), typeof( int ), typeof( int ), typeof( int ) )
			.Field( "Zero" )
			.Field( "MinValue" )
			.Field( "MaxValue" )
			.Property( "Ticks" )
			.Property( "Days" )
			.Property( "Hours" )
			.Property( "Minutes" )
			.Property( "Seconds" )
			.Property( "Milliseconds" )
			.Property( "TotalDays" )
			.Property( "TotalHours" )
			.Property( "TotalMinutes" )
			.Property( "TotalSeconds" )
			.Property( "TotalMilliseconds" )
			.Method( "FromTicks", typeof( long ) )
			.Method( "FromDays", typeof( double ) )
			.Method( "FromHours", typeof( double ) )
			.Method( "FromMinutes", typeof( double ) )
			.Method( "FromSeconds", typeof( double ) )
			.Method( "FromMilliseconds", typeof( double ) )
			.Method( "Add", typeof( TimeSpan ) )
			.Method( "Subtract", typeof( TimeSpan ) )
			.Method( "Negate" )
			.Method( "Duration" )
			.Method( "Compare", typeof( TimeSpan ), typeof( TimeSpan ) )
			.Method( "Parse", typeof( string ) )
			.Method( "Parse", typeof( string ), typeof( IFormatProvider ) )
			.Method( "ParseExact", typeof( string ), typeof( string ), typeof( IFormatProvider ) );

		catalog.For( typeof( CultureInfo ) )
			.Constructor( typeof( string ) )
			.ReadOnlyStaticProperty( nameof( CultureInfo.CurrentCulture ) )
			.ReadOnlyStaticProperty( nameof( CultureInfo.CurrentUICulture ) )
			.Property( "InvariantCulture" )
			.Property( "Name" )
			.Property( "EnglishName" )
			.Property( "NativeName" )
			.Method( "GetCultureInfo", typeof( string ) );

		catalog.For( typeof( IFormatProvider ) );

		catalog.For( typeof( TextReader ) )
			.Method( "Peek" )
			.Method( "Read" )
			.Method( "Read", typeof( char[] ), typeof( int ), typeof( int ) )
			.Method( "ReadBlock", typeof( char[] ), typeof( int ), typeof( int ) )
			.Method( "ReadLine" )
			.Method( "ReadToEnd" )
			.Method( "ReadLineAsync" )
			.Method( "ReadToEndAsync" )
			.Method( "Close" )
			.Method( "Dispose" );

		catalog.For( typeof( StreamReader ) )
			.Property( "BaseStream" )
			.Property( "CurrentEncoding" );

		catalog.For( typeof( SafeStreamReader ), exposeName: false )
			.Constructor( typeof( Stream ) )
			.Constructor( typeof( Stream ), typeof( bool ) )
			.Constructor( typeof( Stream ), typeof( Encoding ) )
			.Constructor( typeof( Stream ), typeof( Encoding ), typeof( bool ) )
			.Constructor( typeof( Stream ), typeof( Encoding ), typeof( bool ), typeof( int ) )
			.Constructor( typeof( Stream ), typeof( Encoding ), typeof( bool ), typeof( int ), typeof( bool ) );

		catalog.For( typeof( GZipStream ) )
			.Property( "BaseStream" );

		catalog.For( typeof( SafeGZipStream ), exposeName: false )
			.Constructor( typeof( Stream ), typeof( CompressionMode ) )
			.Constructor( typeof( Stream ), typeof( CompressionMode ), typeof( bool ) )
			.Constructor( typeof( Stream ), typeof( CompressionLevel ) )
			.Constructor( typeof( Stream ), typeof( CompressionLevel ), typeof( bool ) );

		catalog.For( typeof( DeflateStream ) )
			.Property( "BaseStream" );

		catalog.For( typeof( SafeDeflateStream ), exposeName: false )
			.Constructor( typeof( Stream ), typeof( CompressionMode ) )
			.Constructor( typeof( Stream ), typeof( CompressionMode ), typeof( bool ) )
			.Constructor( typeof( Stream ), typeof( CompressionLevel ) )
			.Constructor( typeof( Stream ), typeof( CompressionLevel ), typeof( bool ) );

		catalog.For( typeof( CompressionMode ) )
			.Field( "Compress" )
			.Field( "Decompress" );

		catalog.For( typeof( CompressionLevel ) )
			.Field( "Optimal" )
			.Field( "Fastest" )
			.Field( "NoCompression" )
			.Field( "SmallestSize" );

		catalog.For( typeof( Regex ) )
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( RegexOptions ) )
			.Constructor( typeof( string ), typeof( RegexOptions ), typeof( TimeSpan ) )
			.Method( "IsMatch", typeof( string ) )
			.Method( "IsMatch", typeof( string ), typeof( string ) )
			.Method( "Match", typeof( string ) )
			.Method( "Match", typeof( string ), typeof( string ) )
			.Method( "Matches", typeof( string ) )
			.Method( "Matches", typeof( string ), typeof( string ) )
			.Method( "Replace", typeof( string ), typeof( string ) )
			.Method( "Replace", typeof( string ), typeof( string ), typeof( string ) )
			.Method( "Split", typeof( string ) )
			.Method( "Escape", typeof( string ) )
			.Method( "Unescape", typeof( string ) );

		catalog.For( typeof( RegexOptions ) )
			.Field( "None" )
			.Field( "IgnoreCase" )
			.Field( "Multiline" )
			.Field( "ExplicitCapture" )
			.Field( "Singleline" )
			.Field( "IgnorePatternWhitespace" )
			.Field( "RightToLeft" )
			.Field( "CultureInvariant" )
			.Field( "NonBacktracking" );

		catalog.For( typeof( System.Text.RegularExpressions.Match ) )
			.Property( "Groups" )
			.Method( "NextMatch" );

		catalog.For( typeof( System.Text.RegularExpressions.Group ) )
			.Property( "Success" )
			.Property( "Captures" )
			.Property( "Name" );

		catalog.For( typeof( Capture ) )
			.Property( "Value" )
			.Property( "Index" )
			.Property( "Length" );

		catalog.For( typeof( GroupCollection ) )
			.Property( "Count" )
			.Property( "Item", typeof( int ) )
			.Property( "Item", typeof( string ) );

		catalog.For( typeof( CaptureCollection ) )
			.Property( "Count" )
			.Property( "Item", typeof( int ) );

		catalog.For( typeof( MatchCollection ) )
			.Property( "Count" )
			.Property( "Item", typeof( int ) );

		catalog.For( typeof( SHA256 ) )
			.Method( "HashData", typeof( System.IO.Stream ) )
			.Method( "HashData", typeof( byte[] ) );

		catalog.For( typeof( KeyValuePair<,> ) )
			.Constructor( typeof( KeyValuePair<,> ).GetGenericArguments()[0], typeof( KeyValuePair<,> ).GetGenericArguments()[1] )
			.Property( "Key" )
			.Property( "Value" );

		catalog.For( typeof( Enum ) )
			.GenericMethod( "IsDefined", Type.MakeGenericMethodParameter( 0 ) )
			.Method( "HasFlag", typeof( Enum ) )
			.GenericMethod( "Parse", typeof( string ) )
			.GenericMethod( "Parse", typeof( string ), typeof( bool ) )
			.GenericMethod( "TryParse", typeof( string ), Type.MakeGenericMethodParameter( 0 ).MakeByRefType() )
			.GenericMethod( "TryParse", typeof( string ), typeof( bool ), Type.MakeGenericMethodParameter( 0 ).MakeByRefType() )
			.GenericMethod( "GetNames" )
			.GenericMethod( "GetValues" );

		catalog.For( typeof( IReadOnlyDictionary<,> ) )
			.Property( "Keys" )
			.Property( "Values" )
			.Property( "Item", typeof( IReadOnlyDictionary<,> ).GetGenericArguments()[0] )
			.Method( "ContainsKey", typeof( IReadOnlyDictionary<,> ).GetGenericArguments()[0] )
			.Method( "TryGetValue", typeof( IReadOnlyDictionary<,> ).GetGenericArguments()[0], typeof( IReadOnlyDictionary<,> ).GetGenericArguments()[1].MakeByRefType() );

		catalog.For( typeof( IDictionary<,> ) )
			.Property( "Keys" )
			.Property( "Values" )
			.Property( "Item", typeof( IDictionary<,> ).GetGenericArguments()[0] )
			.Method( "ContainsKey", typeof( IDictionary<,> ).GetGenericArguments()[0] )
			.Method( "TryGetValue", typeof( IDictionary<,> ).GetGenericArguments()[0], typeof( IDictionary<,> ).GetGenericArguments()[1].MakeByRefType() )
			.Method( "Add", typeof( IDictionary<,> ).GetGenericArguments()[0], typeof( IDictionary<,> ).GetGenericArguments()[1] )
			.Method( "Remove", typeof( IDictionary<,> ).GetGenericArguments()[0] );

		catalog.For( typeof( DateTimeOffset ) )
			.Property( "UtcDateTime" )
			.Method( "ToOffset", typeof( TimeSpan ) )
			.Method( "Add", typeof( TimeSpan ) )
			.Method( "AddDays", typeof( double ) )
			.Method( "AddHours", typeof( double ) )
			.Method( "AddMinutes", typeof( double ) )
			.Method( "AddSeconds", typeof( double ) )
			.Method( "Subtract", typeof( TimeSpan ) )
			.Method( "Subtract", typeof( DateTimeOffset ) )
			.Method( "Parse", typeof( string ) )
			.Method( "Parse", typeof( string ), typeof( IFormatProvider ) )
			.Method( "Parse", typeof( string ), typeof( IFormatProvider ), typeof( DateTimeStyles ) )
			.Method( "TryParse", typeof( string ), typeof( DateTimeOffset ).MakeByRefType() )
			.Method( "TryParse", typeof( string ), typeof( IFormatProvider ), typeof( DateTimeStyles ), typeof( DateTimeOffset ).MakeByRefType() )
			.Method( "ParseExact", typeof( string ), typeof( string ), typeof( IFormatProvider ) )
			.Method( "ParseExact", typeof( string ), typeof( string ), typeof( IFormatProvider ), typeof( DateTimeStyles ) )
			.Method( "TryParseExact", typeof( string ), typeof( string ), typeof( IFormatProvider ), typeof( DateTimeStyles ), typeof( DateTimeOffset ).MakeByRefType() )
			.Property( "UtcNow" )
			.Property( "Offset" )
			.Method( "FromUnixTimeSeconds", typeof( long ) )
			.Method( "FromUnixTimeMilliseconds", typeof( long ) )
			.Method( "ToUnixTimeSeconds" )
			.Method( "ToUnixTimeMilliseconds" );

		catalog.For( typeof( DateTimeStyles ) )
			.Field( "None" )
			.Field( "AllowLeadingWhite" )
			.Field( "AllowTrailingWhite" )
			.Field( "AllowInnerWhite" )
			.Field( "AllowWhiteSpaces" )
			.Field( "AdjustToUniversal" )
			.Field( "AssumeLocal" )
			.Field( "AssumeUniversal" );

		{
			var key = Type.MakeGenericMethodParameter( 0 );
			var value = Type.MakeGenericMethodParameter( 1 );
			var dictionary = typeof( IReadOnlyDictionary<,> ).MakeGenericType( key, value );

			catalog.For( typeof( System.Collections.Generic.CollectionExtensions ) )
				.GenericMethod( "GetValueOrDefault", 2, dictionary, key )
				.GenericMethod( "GetValueOrDefault", 2, dictionary, key, value );
		}

		catalog.For( typeof( Uri ) )
			.Method( "EscapeDataString", typeof( string ) )
			.Method( "UnescapeDataString", typeof( string ) )
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( UriKind ) )
			.Constructor( typeof( Uri ), typeof( string ) )
			.Property( "Scheme" )
			.Property( "Host" )
			.Property( "AbsolutePath" )
			.Property( "Query" )
			.Property( "AbsoluteUri" )
			.Property( "IsAbsoluteUri" )
			.Method( "TryCreate", typeof( string ), typeof( UriKind ), typeof( Uri ).MakeByRefType() )
			.Method( "TryCreate", typeof( Uri ), typeof( string ), typeof( Uri ).MakeByRefType() );

		catalog.For( typeof( UriKind ) )
			.Field( "Relative" )
			.Field( "Absolute" )
			.Field( "RelativeOrAbsolute" );

		catalog.For( typeof( WebUtility ) )
			.Method( "UrlEncode", typeof( string ) )
			.Method( "UrlDecode", typeof( string ) )
			.Method( "HtmlEncode", typeof( string ) )
			.Method( "HtmlDecode", typeof( string ) );

		catalog.For( typeof( System.Buffer ) )
			.Method( "BlockCopy", typeof( Array ), typeof( int ), typeof( Array ), typeof( int ), typeof( int ) )
			.Method( "ByteLength", typeof( Array ) )
			.Method( "GetByte", typeof( Array ), typeof( int ) )
			.Method( "SetByte", typeof( Array ), typeof( int ), typeof( byte ) );

		catalog.For( typeof( PriorityQueue<,> ) )
			.Constructor()
			.Constructor( typeof( int ) )
			.Property( "Count" )
			.Method( "Enqueue", typeof( PriorityQueue<,> ).GetGenericArguments()[0], typeof( PriorityQueue<,> ).GetGenericArguments()[1] )
			.Method( "Dequeue" )
			.Method( "Peek" )
			.Method( "TryDequeue", typeof( PriorityQueue<,> ).GetGenericArguments()[0].MakeByRefType(), typeof( PriorityQueue<,> ).GetGenericArguments()[1].MakeByRefType() );

		catalog.For( typeof( Stopwatch ) )
			.Constructor()
			.Method( "StartNew" )
			.Method( "Start" )
			.Method( "Stop" )
			.Method( "Restart" )
			.Property( "Elapsed" )
			.Property( "ElapsedMilliseconds" )
			.Property( "IsRunning" );

		catalog.For( typeof( BinaryPrimitives ) )
			.ScopedMethod( "ReadSingleBigEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteSingleBigEndian", typeof( Span<byte> ), typeof( float ) )
			.ScopedMethod( "ReadDoubleBigEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteDoubleBigEndian", typeof( Span<byte> ), typeof( double ) )
			.ScopedMethod( "ReadSingleLittleEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteSingleLittleEndian", typeof( Span<byte> ), typeof( float ) )
			.ScopedMethod( "ReadDoubleLittleEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteDoubleLittleEndian", typeof( Span<byte> ), typeof( double ) )
			.Method( "ReverseEndianness", typeof( short ) )
			.Method( "ReverseEndianness", typeof( ushort ) )
			.Method( "ReverseEndianness", typeof( int ) )
			.Method( "ReverseEndianness", typeof( uint ) )
			.Method( "ReverseEndianness", typeof( long ) )
			.Method( "ReverseEndianness", typeof( ulong ) )
			.ScopedMethod( "ReadInt16BigEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteInt16BigEndian", typeof( Span<byte> ), typeof( short ) )
			.ScopedMethod( "ReadInt16LittleEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteInt16LittleEndian", typeof( Span<byte> ), typeof( short ) )
			.ScopedMethod( "ReadUInt16BigEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteUInt16BigEndian", typeof( Span<byte> ), typeof( ushort ) )
			.ScopedMethod( "ReadUInt16LittleEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteUInt16LittleEndian", typeof( Span<byte> ), typeof( ushort ) )
			.ScopedMethod( "ReadInt32BigEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteInt32BigEndian", typeof( Span<byte> ), typeof( int ) )
			.ScopedMethod( "ReadInt32LittleEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteInt32LittleEndian", typeof( Span<byte> ), typeof( int ) )
			.ScopedMethod( "ReadUInt32BigEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteUInt32BigEndian", typeof( Span<byte> ), typeof( uint ) )
			.ScopedMethod( "ReadUInt32LittleEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteUInt32LittleEndian", typeof( Span<byte> ), typeof( uint ) )
			.ScopedMethod( "ReadInt64BigEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteInt64BigEndian", typeof( Span<byte> ), typeof( long ) )
			.ScopedMethod( "ReadInt64LittleEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteInt64LittleEndian", typeof( Span<byte> ), typeof( long ) )
			.ScopedMethod( "ReadUInt64BigEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteUInt64BigEndian", typeof( Span<byte> ), typeof( ulong ) )
			.ScopedMethod( "ReadUInt64LittleEndian", typeof( ReadOnlySpan<byte> ) )
			.ScopedMethod( "WriteUInt64LittleEndian", typeof( Span<byte> ), typeof( ulong ) );

		catalog.For( typeof( SortedDictionary<,> ) )
			.Constructor()
			.Property( "Count" )
			.Property( "Keys" )
			.Property( "Values" )
			.Property( "Item", typeof( SortedDictionary<,> ).GetGenericArguments()[0] )
			.Method( "Add", typeof( SortedDictionary<,> ).GetGenericArguments()[0], typeof( SortedDictionary<,> ).GetGenericArguments()[1] )
			.Method( "ContainsKey", typeof( SortedDictionary<,> ).GetGenericArguments()[0] )
			.Method( "TryGetValue", typeof( SortedDictionary<,> ).GetGenericArguments()[0], typeof( SortedDictionary<,> ).GetGenericArguments()[1].MakeByRefType() )
			.Method( "Remove", typeof( SortedDictionary<,> ).GetGenericArguments()[0] )
			.Method( "Clear" );

		catalog.For( typeof( SortedSet<> ) )
			.Constructor()
			.Property( "Count" )
			.Property( "Min" )
			.Property( "Max" )
			.Method( "Add", typeof( SortedSet<> ).GetGenericArguments()[0] )
			.Method( "Contains", typeof( SortedSet<> ).GetGenericArguments()[0] )
			.Method( "Remove", typeof( SortedSet<> ).GetGenericArguments()[0] )
			.Method( "Clear" );

		catalog.For( typeof( System.Version ) )
			.Constructor( typeof( int ), typeof( int ) )
			.Constructor( typeof( int ), typeof( int ), typeof( int ) )
			.Constructor( typeof( int ), typeof( int ), typeof( int ), typeof( int ) )
			.Property( "Major" )
			.Property( "Minor" )
			.Property( "Build" )
			.Property( "Revision" )
			.Method( "Parse", typeof( string ) )
			.Method( "TryParse", typeof( string ), typeof( System.Version ).MakeByRefType() )
			.Method( "CompareTo", typeof( System.Version ) );

		catalog.For( typeof( ArgumentException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) )
			.Constructor( typeof( string ), typeof( string ), typeof( Exception ) )
			.Property( "ParamName" );

		catalog.For( typeof( ArgumentNullException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( string ) )
			.Method( "ThrowIfNull", typeof( object ), typeof( string ) );

		catalog.For( typeof( ArgumentOutOfRangeException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( string ) )
			.Constructor( typeof( string ), typeof( object ), typeof( string ) )
			.Property( "ActualValue" );

		catalog.For( typeof( InvalidOperationException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) );

		foreach ( var type in new[] { typeof( Span<byte> ), typeof( ReadOnlySpan<byte> ) } )
		{
			catalog.For( type, exposeName: false )
				.Property( "Length" )
				.Property( "IsEmpty" )
				.ScopedMethod( "Slice", typeof( int ) )
				.ScopedMethod( "Slice", typeof( int ), typeof( int ) )
				.ScopedMethod( "CopyTo", typeof( Span<byte> ) )
				.ScopedMethod( "TryCopyTo", typeof( Span<byte> ) )
				.Method( "ToArray" )
				.ScopedMethod( "op_Implicit", typeof( byte[] ) );

			if ( type == typeof( Span<byte> ) )
			{
				catalog.Method( "Fill", typeof( byte ) )
					.Method( "Clear" )
					.ScopedMethod( "op_Implicit", typeof( Span<byte> ) );
			}
		}

		catalog.For( typeof( Memory<> ) );

		catalog.For( typeof( ReadOnlyMemory<> ) );

		catalog.For( typeof( Memory<byte> ), exposeName: false )
			.Constructor( typeof( byte[] ) )
			.Constructor( typeof( byte[] ), typeof( int ), typeof( int ) )
			.ScopedProperty( "Span" )
			.Property( "Length" )
			.Property( "IsEmpty" )
			.Method( "Slice", typeof( int ) )
			.Method( "Slice", typeof( int ), typeof( int ) )
			.Method( "ToArray" )
			.Method( "op_Implicit", typeof( byte[] ) )
			.Method( "op_Implicit", typeof( Memory<byte> ) );

		catalog.For( typeof( ReadOnlyMemory<byte> ), exposeName: false )
			.Constructor( typeof( byte[] ) )
			.Constructor( typeof( byte[] ), typeof( int ), typeof( int ) )
			.ScopedProperty( "Span" )
			.Property( "Length" )
			.Property( "IsEmpty" )
			.Method( "Slice", typeof( int ) )
			.Method( "Slice", typeof( int ), typeof( int ) )
			.Method( "ToArray" )
			.Method( "op_Implicit", typeof( byte[] ) );

		catalog.For( typeof( ArraySegment<> ) );

		catalog.For( typeof( ArraySegment<byte> ), exposeName: false )
			.Constructor( typeof( byte[] ) )
			.Constructor( typeof( byte[] ), typeof( int ), typeof( int ) )
			.Property( "Array" )
			.Property( "Offset" )
			.Property( "Count" )
			.Method( "Slice", typeof( int ) )
			.Method( "Slice", typeof( int ), typeof( int ) )
			.Method( "ToArray" );

		catalog.For( typeof( IOException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) );

		catalog.For( typeof( FileNotFoundException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) )
			.Constructor( typeof( string ), typeof( string ), typeof( Exception ) )
			.Property( "FileName" );

		catalog.For( typeof( EndOfStreamException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) );

		catalog.For( typeof( InvalidDataException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) );

		catalog.For( typeof( JsonException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) )
			.Property( "Path" )
			.Property( "LineNumber" )
			.Property( "BytePositionInLine" );

		catalog.For( typeof( FormatException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) );

		foreach ( var type in new[] { typeof( IEqualityComparer<> ), typeof( EqualityComparer<> ) } )
		{
			var item = type.GetGenericArguments()[0];
			catalog.For( type ).Method( "Equals", item, item ).Method( "GetHashCode", item );
			if ( !type.IsInterface )
			{
				catalog.Property( "Default" );
			}
		}

		foreach ( var type in new[] { typeof( IComparer<> ), typeof( Comparer<> ) } )
		{
			var item = type.GetGenericArguments()[0];
			catalog.For( type ).Method( "Compare", item, item );
			if ( !type.IsInterface )
			{
				catalog.Property( "Default" );
			}
		}

		catalog.For( typeof( Utf8JsonWriter ) )
			.Constructor( typeof( Stream ), typeof( JsonWriterOptions ) )
			.Method( "WriteStartObject" )
			.Method( "WriteStartArray" )
			.Method( "WriteEndObject" )
			.Method( "WriteEndArray" )
			.Method( "WritePropertyName", typeof( string ) )
			.Method( "WriteStringValue", typeof( string ) )
			.Method( "WriteNumberValue", typeof( int ) )
			.Method( "WriteNumberValue", typeof( long ) )
			.Method( "WriteNumberValue", typeof( double ) )
			.Method( "WriteNumberValue", typeof( decimal ) )
			.Method( "WriteBooleanValue", typeof( bool ) )
			.Method( "WriteNullValue" )
			.Method( "Flush" )
			.Method( "Dispose" );

		catalog.For( typeof( JsonWriterOptions ) )
			.Property( "Indented" );

		foreach ( var type in new[] { typeof( ISet<> ), typeof( IReadOnlySet<> ) } )
		{
			var item = type.GetGenericArguments()[0];
			var sequence = typeof( IEnumerable<> ).MakeGenericType( item );
			catalog.For( type )
				.Method( "Overlaps", sequence )
				.Method( "IsSubsetOf", sequence )
				.Method( "IsSupersetOf", sequence )
				.Method( "IsProperSubsetOf", sequence )
				.Method( "IsProperSupersetOf", sequence )
				.Method( "SetEquals", sequence )
				.Method( type == typeof( ISet<> ) ? "Add" : "Contains", item );
		}

		catalog.For( typeof( ImmutableArray ) )
			.GenericMethod( "Create" )
			.GenericMethod( "Create", Type.MakeGenericMethodParameter( 0 ) )
			.GenericMethod( "Create", Type.MakeGenericMethodParameter( 0 ).MakeArrayType() )
			.GenericMethod( "CreateRange", typeof( IEnumerable<> ).MakeGenericType( Type.MakeGenericMethodParameter( 0 ) ) );

		catalog.For( typeof( ImmutableArray<> ) )
			.Field( "Empty" )
			.Property( "Length" )
			.Property( "IsDefaultOrEmpty" )
			.Property( "Item", typeof( int ) );

		catalog.For( typeof( HashCode ) )
			.GenericMethod( "Add", Type.MakeGenericMethodParameter( 0 ) )
			.Method( "ToHashCode" );

		// Combine<T1, ..., Tn> takes exactly one argument of each corresponding type.
		for ( int arity = 1; arity <= 8; arity++ )
		{
			var parameters = Enumerable.Range( 0, arity ).Select( Type.MakeGenericMethodParameter ).ToArray();
			catalog.GenericMethod( "Combine", arity, parameters );
		}

		catalog.For( typeof( OperationCanceledException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( CancellationToken ) )
			.Constructor( typeof( string ), typeof( CancellationToken ) )
			.Constructor( typeof( string ), typeof( Exception ) )
			.Constructor( typeof( string ), typeof( Exception ), typeof( CancellationToken ) )
			.Property( "CancellationToken" );

		catalog.For( typeof( TaskCanceledException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) )
			.Constructor( typeof( string ), typeof( Exception ), typeof( CancellationToken ) )
			.Constructor( typeof( Task ) );

		catalog.For( typeof( TimeoutException ) )
			.Constructor()
			.Constructor( typeof( string ) )
			.Constructor( typeof( string ), typeof( Exception ) );

		var element = Type.MakeGenericMethodParameter( 0 );
		var array = element.MakeArrayType();
		catalog.For( typeof( MemoryExtensions ), exposeName: false )
			.ClosedGenericMethod( "AsMemory", typeof( byte ), array )
			.ClosedGenericMethod( "AsMemory", typeof( byte ), array, typeof( int ) )
			.ClosedGenericMethod( "AsMemory", typeof( byte ), array, typeof( int ), typeof( int ) )
			.ClosedGenericMethod( "AsSpan", typeof( byte ), array )
			.ClosedGenericMethod( "AsSpan", typeof( byte ), array, typeof( int ) )
			.ClosedGenericMethod( "AsSpan", typeof( byte ), array, typeof( int ), typeof( int ) );

		var mutable = Type.MakeGenericSignatureType( typeof( Span<> ), element );
		var readOnly = Type.MakeGenericSignatureType( typeof( ReadOnlySpan<> ), element );
		foreach ( var receiver in new[] { mutable, readOnly } )
		{
			catalog.ClosedScopedMethod( "SequenceEqual", typeof( byte ), receiver, readOnly )
				.ClosedScopedMethod( "StartsWith", typeof( byte ), receiver, readOnly )
				.ClosedScopedMethod( "EndsWith", typeof( byte ), receiver, readOnly );
		}

		catalog.For( typeof( TaskCompletionSource<> ) )
			.Constructor()
			.Constructor( typeof( TaskCreationOptions ) )
			.Property( "Task" )
			.Method( "TrySetResult", typeof( TaskCompletionSource<> ).GetGenericArguments()[0] )
			.Method( "TrySetCanceled" )
			.Method( "TrySetCanceled", typeof( CancellationToken ) )
			.Method( "TrySetException", typeof( Exception ) );

		catalog.For( typeof( TaskCreationOptions ) )
			.Field( "None" )
			.Field( "RunContinuationsAsynchronously" );

		catalog.For( typeof( TaskCompletionSource ) )
			.Constructor()
			.Constructor( typeof( TaskCreationOptions ) )
			.Property( "Task" )
			.Method( "TrySetResult" )
			.Method( "TrySetCanceled" )
			.Method( "TrySetCanceled", typeof( CancellationToken ) )
			.Method( "TrySetException", typeof( Exception ) );

		catalog.For( typeof( IEquatable<> ) )
			.Method( "Equals", typeof( IEquatable<> ).GetGenericArguments()[0] );

		catalog.For( typeof( IComparable<> ) )
			.Method( "CompareTo", typeof( IComparable<> ).GetGenericArguments()[0] );

		{
			var arguments = typeof( ConcurrentDictionary<,> ).GetGenericArguments();
			var key = arguments[0];
			var value = arguments[1];
			var create = typeof( Func<,> ).MakeGenericType( key, value );
			var update = typeof( Func<,,> ).MakeGenericType( key, value, value );

			catalog.For( typeof( ConcurrentDictionary<,> ) )
				.Constructor()
				.Method( "GetOrAdd", key, value )
				.Method( "GetOrAdd", key, create )
				.Method( "AddOrUpdate", key, value, update )
				.Method( "AddOrUpdate", key, create, update )
				.Property( "Count" )
				.Property( "Item", key )
				.Method( "TryAdd", key, value )
				.Method( "TryGetValue", key, value.MakeByRefType() )
				.Method( "TryUpdate", key, value, value )
				.Method( "TryRemove", key, value.MakeByRefType() );
		}

		catalog.For( typeof( SemaphoreSlim ) )
			.Constructor( typeof( int ) )
			.Constructor( typeof( int ), typeof( int ) )
			.Property( "CurrentCount" )
			.Method( "WaitAsync" )
			.Method( "WaitAsync", typeof( CancellationToken ) )
			.Method( "WaitAsync", typeof( int ) )
			.Method( "WaitAsync", typeof( TimeSpan ) )
			.Method( "WaitAsync", typeof( int ), typeof( CancellationToken ) )
			.Method( "WaitAsync", typeof( TimeSpan ), typeof( CancellationToken ) )
			.Method( "Release" )
			.Method( "Release", typeof( int ) )
			.Method( "Dispose" );

		catalog.For( typeof( ValueTask ) )
			.Constructor( typeof( Task ) )
			.Method( "AsTask" )
			.Property( "IsCompletedSuccessfully" );

		catalog.For( typeof( ValueTask<> ) )
			.Constructor( typeof( ValueTask<> ).GetGenericArguments()[0] )
			.Constructor( typeof( Task<> ).MakeGenericType( typeof( ValueTask<> ).GetGenericArguments()[0] ) )
			.Method( "AsTask" )
			.Property( "IsCompletedSuccessfully" );

		catalog.For( typeof( BitOperations ) )
			.Method( "PopCount", typeof( uint ) )
			.Method( "LeadingZeroCount", typeof( uint ) )
			.Method( "TrailingZeroCount", typeof( uint ) )
			.Method( "RotateLeft", typeof( uint ), typeof( int ) )
			.Method( "RotateRight", typeof( uint ), typeof( int ) )
			.Method( "PopCount", typeof( ulong ) )
			.Method( "LeadingZeroCount", typeof( ulong ) )
			.Method( "TrailingZeroCount", typeof( ulong ) )
			.Method( "RotateLeft", typeof( ulong ), typeof( int ) )
			.Method( "RotateRight", typeof( ulong ), typeof( int ) );

		catalog.For( typeof( Lazy<> ) )
			.Constructor( typeof( Func<> ).MakeGenericType( typeof( Lazy<> ).GetGenericArguments()[0] ) )
			.Property( "Value" )
			.Property( "IsValueCreated" );

		(contracts, Types) = catalog.Build();
	}

	/// <summary>
	/// Framework enums expose the named constants listed in their contracts.
	/// </summary>
	internal static bool RequiresListedEnumFields( Type enumType ) => contracts.ContainsKey( enumType );

	/// <summary>
	/// A private runtime implementation inherits the approved instance members of its public contract.
	/// Constructors and static members belong only to the named type.
	/// </summary>
	internal static void AddMembers( Type type, List<MemberInfo> members )
	{
		for ( var owner = type; owner is not null; owner = owner.BaseType )
		{
			var definition = owner;
			if ( !contracts.TryGetValue( owner, out var approved ) )
			{
				if ( !owner.IsConstructedGenericType )
				{
					continue;
				}

				definition = owner.GetGenericTypeDefinition();
				if ( !contracts.TryGetValue( definition, out approved ) )
				{
					continue;
				}
			}

			foreach ( var member in approved )
			{
				if ( type != owner && !IsInstanceMember( member ) )
				{
					continue;
				}

				var bound = owner == definition ? member : owner.GetMemberWithSameMetadataDefinitionAs( member );

				// A generic owner's closed signature depends on the script's type arguments.
				if ( definition.IsGenericTypeDefinition && !ScriptSafety.IsScriptSafe( bound ) )
				{
					continue;
				}

				if ( !members.Contains( bound ) )
				{
					members.Add( bound );
				}
			}
		}
	}

	private static bool IsInstanceMember( MemberInfo member ) => member switch
	{
		MethodInfo method => !method.IsStatic,
		PropertyInfo property => property.GetMethod is { IsStatic: false },
		FieldInfo field => !field.IsStatic,
		_ => false
	};

	/// <summary>
	/// Supplies framework interface members on native implementations that have no catalog entry of their own.
	/// Prefer the mutable dictionary or set contract when a receiver implements both views of the same collection.
	/// </summary>
	internal static IEnumerable<MemberInfo> GetInterfaceMembers( Type type, Type receiver )
	{
		if ( !type.IsConstructedGenericType || !type.IsInterface )
		{
			return [];
		}

		var definition = type.GetGenericTypeDefinition();
		if ( !contracts.TryGetValue( definition, out var approved ) )
		{
			return [];
		}

		var mutable = definition == typeof( IReadOnlyDictionary<,> ) ? typeof( IDictionary<,> )
			: definition == typeof( IReadOnlySet<> ) ? typeof( ISet<> ) : null;
		if ( receiver is not null && mutable is not null && mutable.MakeGenericType( type.GetGenericArguments() ).IsAssignableFrom( receiver ) )
		{
			return [];
		}

		return approved;
	}

	/// <summary>
	/// Used only during static initialization. Starting the next type freezes the previous
	/// member list and reuses its scratch storage for the next declaration.
	/// </summary>
	private sealed class CatalogBuilder
	{
		private readonly Dictionary<Type, ImmutableArray<MemberInfo>> entries = [];
		private readonly List<MemberInfo> members = [];
		private readonly List<Type> names = [];
		private Type type;

		internal CatalogBuilder For( Type owner, bool exposeName = true )
		{
			FinishType();
			type = owner;
			if ( exposeName )
			{
				names.Add( owner );
			}

			return this;
		}

		internal (FrozenDictionary<Type, ImmutableArray<MemberInfo>>, ImmutableArray<Type>) Build()
		{
			FinishType();
			names.AddRange( CallbackTypes );
			return (entries.ToFrozenDictionary(), [.. names]);
		}

		private void FinishType()
		{
			if ( type is not null )
			{
				entries.Add( type, [.. members] );
				members.Clear();
			}
		}

		private const BindingFlags Declared = BindingFlags.Public | BindingFlags.DeclaredOnly
			| BindingFlags.Instance | BindingFlags.Static | BindingFlags.ExactBinding;

		private CatalogBuilder Add( MemberInfo member, string name, bool scoped = false )
		{
			if ( member is null )
			{
				throw new MissingMemberException( type.FullName, name );
			}

			if ( scoped || type.IsGenericTypeDefinition || ScriptSafety.IsScriptSafe( member ) )
			{
				members.Add( member );
			}

			return this;
		}

		internal CatalogBuilder Constructor( params Type[] parameters )
			=> Add( type.GetConstructor( Declared, null, parameters, null ), ".ctor" );

		internal CatalogBuilder Method( string name, params Type[] parameters )
			=> Add( type.GetMethod( name, 0, Declared, null, parameters, null ), name );

		/// <summary>
		/// Approves this exact overload for typed execution with borrowed storage.
		/// </summary>
		internal CatalogBuilder ScopedMethod( string name, params Type[] parameters )
			=> Add( type.GetMethod( name, 0, Declared, null, parameters, null ), name, scoped: true );

		internal CatalogBuilder ScopedGenericMethod( string name, params Type[] parameters )
			=> Add( type.GetMethod( name, 1, Declared, null, parameters, null ), name, scoped: true );

		internal CatalogBuilder GenericMethod( string name, params Type[] parameters )
			=> GenericMethod( name, 1, parameters );

		internal CatalogBuilder GenericMethod( string name, int arity, params Type[] parameters )
			=> Add( type.GetMethod( name, arity, Declared, null, parameters, null ), name );

		internal CatalogBuilder ClosedGenericMethod( string name, Type argument, params Type[] parameters )
			=> Add( type.GetMethod( name, 1, Declared, null, parameters, null )?.MakeGenericMethod( argument ), name );

		internal CatalogBuilder ClosedScopedMethod( string name, Type argument, params Type[] parameters )
			=> Add( type.GetMethod( name, 1, Declared, null, parameters, null )?.MakeGenericMethod( argument ), name, scoped: true );

		internal CatalogBuilder Property( string name, params Type[] indices )
			=> Add( type.GetProperty( name, Declared, null, null, indices, null ), name );

		internal CatalogBuilder ScopedProperty( string name )
			=> Add( type.GetProperty( name, Declared, null, null, Type.EmptyTypes, null ), name, scoped: true );

		internal CatalogBuilder ReadOnlyStaticProperty( string name )
		{
			var property = type.GetProperty( name, BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly );
			if ( property?.GetMethod is null || property.GetIndexParameters().Length != 0 )
			{
				throw new MissingMemberException( type.FullName, name );
			}

			return Add( new GetterOnlyProperty( property ), name );
		}

		internal CatalogBuilder Field( string name ) => Add( type.GetField( name, Declared ), name );
	}

	/// <summary>
	/// Publishes a real CLR getter with its original declaring type while omitting the setter
	/// from runtime binding and editor discovery.
	/// </summary>
	private sealed class GetterOnlyProperty( PropertyInfo property ) : PropertyInfo
	{
		/// <inheritdoc />
		public override string Name => property.Name;
		/// <inheritdoc />
		public override Type PropertyType => property.PropertyType;
		/// <inheritdoc />
		public override Type DeclaringType => property.DeclaringType;
		/// <inheritdoc />
		public override Type ReflectedType => property.ReflectedType;
		/// <inheritdoc />
		public override PropertyAttributes Attributes => property.Attributes;
		/// <inheritdoc />
		public override bool CanRead => true;
		/// <inheritdoc />
		public override bool CanWrite => false;

		/// <inheritdoc />
		public override MethodInfo GetGetMethod( bool nonPublic ) => property.GetGetMethod( nonPublic );
		/// <inheritdoc />
		public override MethodInfo GetSetMethod( bool nonPublic ) => null;
		/// <inheritdoc />
		public override MethodInfo[] GetAccessors( bool nonPublic ) => [GetGetMethod( nonPublic )];
		/// <inheritdoc />
		public override ParameterInfo[] GetIndexParameters() => [];
		/// <inheritdoc />
		public override object GetValue( object obj, BindingFlags flags, Binder binder, object[] index, CultureInfo culture )
			=> property.GetValue( obj, flags, binder, index, culture );

		/// <inheritdoc />
		public override void SetValue( object obj, object value, BindingFlags flags, Binder binder, object[] index, CultureInfo culture )
			=> throw new NotSupportedException();

		/// <inheritdoc />
		public override object[] GetCustomAttributes( bool inherit ) => property.GetCustomAttributes( inherit );
		/// <inheritdoc />
		public override object[] GetCustomAttributes( Type type, bool inherit ) => property.GetCustomAttributes( type, inherit );
		/// <inheritdoc />
		public override bool IsDefined( Type type, bool inherit ) => property.IsDefined( type, inherit );
	}
}
