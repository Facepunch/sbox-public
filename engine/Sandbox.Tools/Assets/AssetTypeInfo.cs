using Sandbox.AssetCompiler;
using Sandbox.Engine;
using System;

namespace Editor;

/// <summary>
/// An asset type the engine has, from <c>bin/assettypes.txt</c>. Game resources' types come from code, see
/// <see cref="AssetTypeAttribute"/>.
/// </summary>
/// <param name="Name">What people see, "Material".</param>
/// <param name="Extension">Of the asset itself: its source, and with _c its compiled file.</param>
/// <param name="OtherExtensions">Other source files that make one, the first there is of these if there's none with its own.</param>
/// <param name="Compiler">What compiles it, or null if nothing does.</param>
/// <param name="IsResource">The engine loads its compiled file.</param>
/// <param name="IsImage">A picture, which can be opened and shown as one.</param>
/// <param name="IsSimple">Only there for other assets to use.</param>
internal sealed record AssetTypeInfo( string Name, string Extension, IReadOnlyList<string> OtherExtensions, string Compiler, bool IsResource, bool IsImage, bool IsSimple )
{
	public string IconLarge { get; init; }
	public string IconSmall { get; init; }
	public string Color { get; init; }
	public string Category { get; init; }
	public bool Hidden { get; init; }
	public bool PrefersIcon { get; init; }

	/// <summary>It counts as compiled whatever happened to its source.</summary>
	public bool AlwaysCompiled { get; init; }

	/// <summary>What it's made from is worth knowing.</summary>
	public bool HasDependencies { get; init; }

	static readonly Lazy<(List<AssetTypeInfo> Types, Dictionary<string, AssetTypeInfo> ByExtension)> table = new( Read );

	public static IReadOnlyList<AssetTypeInfo> All => table.Value.Types;

	/// <summary>The type of a source file, by its extension without the dot, or null.</summary>
	public static AssetTypeInfo ForExtension( string extension ) => table.Value.ByExtension.GetValueOrDefault( extension );

	static (List<AssetTypeInfo>, Dictionary<string, AssetTypeInfo>) Read()
	{
		var types = new List<AssetTypeInfo>();
		var byExtension = new Dictionary<string, AssetTypeInfo>( StringComparer.OrdinalIgnoreCase );
		var file = Kv3TextSerializer.Parse( System.IO.File.ReadAllText( EngineFileSystem.Root.GetFullPath( "bin/assettypes.txt" ) ) );
		foreach ( var entry in file.Root.GetArray( "m_AssetTypes" ) )
		{
			string Text( string name ) => entry.GetString( name ) is { Length: > 0 } text ? text : null;

			var kind = entry.GetString( "_class" );
			var type = new AssetTypeInfo( Text( "m_FriendlyName" ), Text( "m_Ext" ), [.. entry.GetArray( "m_AdditionalExtensions" ).Select( x => x.AsString() )],
				Text( "m_CompilerIdentifier" ), kind == "CResourceAssetTypeInfo", kind == "CBitmapAssetTypeInfo", kind == "CSimpleAssetTypeInfo" )
			{
				IconLarge = Text( "m_IconLg" ),
				IconSmall = Text( "m_IconSm" ),
				Color = Text( "m_Color" ),
				Category = Text( "m_Category" ),
				Hidden = entry.GetBool( "m_bHideTypeByDefault" ),
				PrefersIcon = entry.GetBool( "m_bPrefersIconForThumbnail" ),
				AlwaysCompiled = entry.GetBool( "m_bIgnoreCompiledState" ),
				HasDependencies = kind is "CResourceAssetTypeInfo" or "CMapAssetTypeInfo" or "CShaderAssetTypeInfo",
			};
			types.Add( type );
			foreach ( var extension in type.OtherExtensions.Prepend( type.Extension ) ) byExtension.TryAdd( extension, type );
		}
		return (types, byExtension);
	}
}
