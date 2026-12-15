using System.Text.Json;

namespace Sandbox;

/// <summary>
/// An identifier of a resource, which can be backed by either a GUID, a path, or both.
/// </summary>
public struct ResourceId : IJsonConvert
{
	/// <summary>
	/// Capture a path's current GUID, when it is registered with the resource system (the editor only).
	/// </summary>
	public static ResourceId FromPath( string path )
	{
		return new ResourceId
		{
			Path = path,
			Guid = ResourceServices.PathToGuid( path )
		};
	}

	/// <summary>
	/// True when <see cref="Path"/> names the resource whatever its GUID says: outside the editor, any reference with a path.
	/// A stale GUID, or one another file also carries, doesn't redirect it.
	/// </summary>
	internal readonly bool IsPathAuthoritative => !string.IsNullOrEmpty( Path ) && !ResourceServices.ResolvesByGuid();

	/// <summary>
	/// Bind a package reference to its mounted path before consulting any GUID caches.
	/// Two packages can ship different versions of the same asset. Editor only: elsewhere the path already decides.
	/// </summary>
	internal readonly string ResolvePackagePath()
	{
		if ( Guid is not Guid guid || guid == System.Guid.Empty || IsPathAuthoritative )
			return null;

		var path = ResourceServices.PackagePath( guid, Resource.FixPath( Path ) );
		return string.IsNullOrEmpty( path ) ? null : path;
	}

	/// <summary>
	/// The path this reference names. In the editor the GUID finds a renamed file, falling back to the stored path; elsewhere
	/// the stored path is used whenever there is one, and the GUID only finds resources already known by it.
	/// </summary>
	public readonly string ResolvePath()
	{
		if ( Guid is not Guid guid || guid == System.Guid.Empty || IsPathAuthoritative )
			return Path;

		var path = ResolvePackagePath() ?? ResourceServices.GuidToPath( guid );
		return string.IsNullOrEmpty( path ) ? Path : path;
	}

	/// <summary>
	/// GUID of the resource. The editor prefers it over the path to follow renames; elsewhere the path wins when present.
	/// </summary>
	public Guid? Guid { get; set; }

	/// <summary>
	/// Path to the resource. Authoritative outside the editor; in the editor, feedback and a fallback for the GUID.
	/// </summary>
	public string Path { get; set; }

	public bool IsEmpty => (Guid is null || Guid == System.Guid.Empty) && string.IsNullOrEmpty( Path );

	public static ResourceId Get( Resource resource )
	{
		if ( resource is null ) return default;

		return new ResourceId
		{
			Guid = resource.Guid != default ? resource.Guid : null,
			Path = resource.ResourcePath,
		};
	}

	/// <summary>
	/// Deserialize from Json. Supports guid + path, or just as a simple path string.
	/// </summary>
	static object IJsonConvert.JsonRead( ref Utf8JsonReader reader, Type typeToConvert )
	{
		if ( reader.TokenType == JsonTokenType.String )
		{
			return new ResourceId { Path = reader.GetString() };
		}

		using var doc = JsonDocument.ParseValue( ref reader );
		var root = doc.RootElement;

		if ( root.ValueKind != JsonValueKind.Object )
			return default( ResourceId );

		//
		// Resource reference, either by path or by guid
		//

		Guid? guid = null;
		if ( root.TryGetProperty( "Id", out var idElement ) && idElement.TryGetGuid( out var id ) && id != default )
		{
			guid = id;
		}

		string path = null;
		if ( root.TryGetProperty( "Path", out var pathElement ) )
		{
			path = pathElement.GetString();
		}

		return new ResourceId { Guid = guid, Path = path };
	}

	/// <summary>
	/// Serialize to Json. Guid + Path if guid is known, otherwise just the path.
	/// </summary>
	static void IJsonConvert.JsonWrite( object value, Utf8JsonWriter writer )
	{
		var id = (ResourceId)value;

		if ( id.Guid is not Guid guid || guid == default )
		{
			// no known guid, just write the path
			writer.WriteStringValue( id.Path );
			return;
		}

		writer.WriteStartObject();
		writer.WriteString( "Id", guid );
		writer.WriteString( "Path", id.Path );
		writer.WriteEndObject();
	}


	public static implicit operator ResourceId( string path ) => new() { Path = path };

	public static implicit operator ResourceId( Guid guid ) => new() { Guid = guid };

	public override string ToString() => $"{Path} ({Guid})";

}
