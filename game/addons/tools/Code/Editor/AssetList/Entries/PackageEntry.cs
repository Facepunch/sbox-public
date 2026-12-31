using System.IO;

namespace Editor;

public class PackageEntry : IAssetListEntry
{
	public string Name
	{
		get
		{
			if ( !Package.Public )
				return $"{Package.Title} (hidden)";

			return Package.Title;
		}
	}
	public AssetType AssetType => GetAssetType( Package.TypeName );
	public string Author => Package.Org.Title;
	public string Date => Package.Updated.DateTime.ToString();
	public string Thumb => Package.Thumb;
	public string GetStatusText() => Package.Ident;

	private readonly Color TypeColor;

	public readonly string TypeName;
	public readonly Pixmap IconLarge;
	public readonly Pixmap IconSmall;

	public readonly Package Package;

	private readonly static Dictionary<string, Pixmap> CachedGenericIcons = new();

	public static AssetType GetAssetType( string typeName ) => typeName switch
	{
		"map" => AssetType.MapFile,
		"model" => AssetType.Model,
		"material" => AssetType.Material,
		"sound" => AssetType.SoundFile,
		"shader" => AssetType.Shader,

		_ => null
	};

	public PackageEntry( Package package )
	{
		Package = package;
		IconLarge = Pixmap.FromFile( package.Thumb );

		var assetType = GetAssetType( package.TypeName );

		if ( assetType == null )
		{
			TypeName = package.TypeName;
		}
		else
		{
			TypeName = assetType.FriendlyName;
			TypeColor = assetType.Color;
			IconSmall = assetType.Icon16;
		}
	}

	public void DrawOverlay( Rect rect )
	{

		// Who made it
		Paint.BilinearFiltering = true;
		Paint.Draw( new Rect( rect.Right - 22, rect.Top + 4, 18, 18 ), Package.Org.Thumb );
		Paint.BilinearFiltering = false;
	}

	public void DrawIcon( Rect rect )
	{
		AssetTile.DrawThumbnailBackground( rect );

		Paint.BilinearFiltering = true;
		Paint.Draw( rect, Package.Thumb, borderRadius: 6 );
		Paint.BilinearFiltering = false;
	}

	public void DrawText( Rect rect ) => AssetTile.DrawText( rect, Path.GetFileNameWithoutExtension( Name ), TypeName, TypeColor );

	public bool OnDoubleClicked( AssetList list )
	{
		if ( list.Browser is CloudAssetBrowser browser )
			browser.OnPackageSelected?.Invoke( Package );

		return true;
	}

	public override bool Equals( object obj )
	{
		if ( obj is not PackageEntry pe )
		{
			return false;
		}

		return Package.FullIdent.Equals( pe.Package.FullIdent );
	}

	public override int GetHashCode()
	{
		return Package.FullIdent.GetHashCode();
	}
}
