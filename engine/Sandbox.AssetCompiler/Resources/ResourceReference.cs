using System.Text.Json;
using Borealis.Source2.Resources;

namespace Sandbox.AssetCompiler.Resources;

/// <summary>A resource named in KV3 data, with the id that finds it after it's moved.</summary>
/// <param name="Name">Its path in the mounts, or nothing.</param>
/// <param name="Id">Empty when it has none.</param>
public readonly record struct ResourceReference( string Name, Guid Id )
{
	public bool IsEmpty => string.IsNullOrEmpty( Name ) && Id == default;

	/// <summary>
	/// Reads one as sources have it: a path, or { Id, Path }. Its id is the one the resource has now when the source doesn't
	/// say, or none.
	/// </summary>
	public static ResourceReference Read( CompileContext context, Kv3Value written )
	{
		var name = ResourceNames.Fix( NameOf( written ) );
		if ( written?.Untyped() is Kv3ObjectValue && Guid.TryParse( written.GetString( "Id" ), out var id ) && id != default ) return new( name, id );
		return name.Length == 0 ? default : new( name, FindId( context, name ) );
	}

	/// <summary>The path in one as sources have it, as it's written.</summary>
	public static string NameOf( Kv3Value written ) => written?.Untyped() is Kv3ObjectValue ? written.GetString( "Path" ) : written.AsString();

	/// <summary>As the engine reads it: its name, or its id and name.</summary>
	public Kv3Value ToKv3() => Id == default ? Kv3Format.Resource( Name ) : new Kv3ObjectValue { { "Id", Id.ToString() }, { "Path", Kv3Format.Resource( Name ) } };

	static Guid FindId( CompileContext context, string name )
	{
		if ( context.Resolve( name + ".meta" ) is { } meta )
		{
			try
			{
				using var json = JsonDocument.Parse( context.Session.ReadFile( meta.FullPath ), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip } );
				if ( json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty( "guid", out var guid ) && guid.TryGetGuid( out var id ) ) return id;
			}
			catch ( JsonException )
			{
				// Tools rewrite one they can't read, so until then it's as if there was none
			}
		}

		// Published without its source, which leaves the id in the compiled file
		if ( context.Resolve( name ) is null && context.Resolve( name + "_c" ) is { } compiled )
		{
			var block = ResourceFile.Read( context.Session.ReadFile( compiled.FullPath ) ).Block( "GUID" );
			if ( block.Length == 16 ) return new Guid( block );
		}
		return default;
	}
}
