
namespace Editor.RectEditor;

public partial class RectAssetData
{
	public Settings Settings { get; set; } = new Settings();

	// A save can finish before the asset system picks up the new compiled edit info.
	// An explicitly cleared definition must also win over the previous compiled path.
	internal static string Definition( Asset material, bool readSource = true )
	{
		var document = MaterialSession.Find( material )?.Document;
		if ( readSource && document is null && material.GetSourceFile( true ) is { } source && System.IO.File.Exists( source ) )
			document = MaterialDocument.Load( source );

		var path = document is null ? material.FindStringEditInfo( "SubrectDefinition" )
			: document.Get( "SubrectDefinition", "ToolAttributes" );
		return path?.Trim().Replace( '\\', '/' );
	}

	public static RectAssetData Find( Asset asset ) => Find( asset, out _ );

	internal static RectAssetData Find( Asset asset, out bool hasLayout )
	{
		hasLayout = false;
		if ( asset is null ) return null;

		var path = asset.Path;
		try
		{
			if ( asset.AssetType == AssetType.Material )
			{
				path = Definition( asset );
				if ( string.IsNullOrEmpty( path ) ) return null;
				asset = AssetSystem.FindByPath( path );
			}

			hasLayout = true;
			if ( !path.EndsWith( ".rect", StringComparison.OrdinalIgnoreCase ) ) return null;

			// A package can mount the layout before it has a local source asset.
			var source = asset?.GetSourceFile( true );
			var text = System.IO.File.Exists( source ) ? System.IO.File.ReadAllText( source )
				: FileSystem.Mounted.FileExists( path ) ? FileSystem.Mounted.ReadAllText( path ) : null;

			if ( text is null ) return null;
			if ( string.IsNullOrWhiteSpace( text ) ) return new RectAssetData();
			if ( text.AsSpan().TrimStart().StartsWith( "<" ) )
				text = EditorUtility.KeyValues3ToJson( text );

			return string.IsNullOrWhiteSpace( text ) ? null : Json.Deserialize<RectAssetData>( text );
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException )
		{
			Log.Warning( $"Could not read hotspot layout '{path}': {e.Message}" );
			return null;
		}
	}
}
