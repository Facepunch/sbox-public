namespace Editor;

internal static class ShaderMenu
{
	[Event( "asset.contextmenu", Priority = 50 )]
	public static void OnShaderFileAssetContext( AssetContextMenu e )
	{
		// Are all the files we have selected image assets?
		if ( !e.SelectedList.All( x => x.AssetType == AssetType.Shader ) )
			return;

		if ( e.SelectedList.Count == 1 )
			e.Menu.AddOption( $"Create Material", "image", action: () => CreateMaterialUsingShader( e.SelectedList.FirstOrDefault() ) );

		// A VFX shader (the legacy format) can be written again as Slang beside it
		if ( e.SelectedList.Count == 1 && e.SelectedList[0].Asset?.GetSourceFile( true ) is { } source && ShaderUpgrade.IsLegacy( source ) )
			e.Menu.AddOption( "Upgrade to Slang", "upgrade", action: () => UpgradeToSlang( source ) );
	}

	/// <summary>
	/// Write the shader again as Slang in its place, its VFX source kept beside it as <c>name.shader.legacy</c>, through the
	/// same upgrade and window as the prompt the editor shows on opening a project (<see cref="ShaderUpgradeWindow"/>);
	/// asking first when an earlier upgrade's kept source is there.
	/// </summary>
	private static void UpgradeToSlang( string source )
	{
		var root = Project.Current?.GetRootPath();
		var kept = ShaderUpgrade.LegacyPath( source );
		if ( System.IO.File.Exists( kept ) )
		{
			Dialog.AskConfirm( () => ShaderUpgradeWindow.Open( [source], root, upgradeNow: true, overwrite: true ), $"{System.IO.Path.GetFileName( kept )} is there already, from an earlier upgrade. Replace it with {System.IO.Path.GetFileName( source )}'s source?", "Upgrade to Slang", "Replace" );
			return;
		}

		ShaderUpgradeWindow.Open( [source], root, upgradeNow: true );
	}

	private static void CreateMaterialUsingShader( AssetEntry entry )
	{
		var asset = entry.Asset;
		var assetName = asset.Name;

		var fd = new FileDialog( null );
		fd.Title = "Create Material from Shader..";
		fd.Directory = System.IO.Path.GetDirectoryName( asset.AbsolutePath );
		fd.DefaultSuffix = ".vmat";
		fd.SelectFile( $"{assetName}.vmat" );
		fd.SetFindFile();
		fd.SetModeSave();
		fd.SetNameFilter( "Material File (*.vmat)" );

		if ( !fd.Execute() )
			return;

		var shaderPath = asset.GetCompiledFile();

		var file = $@"
Layer0
{{
	shader ""{shaderPath}""

}}
";
		System.IO.File.WriteAllText( fd.SelectedFile, file );

		var resultAsset = AssetSystem.RegisterFile( fd.SelectedFile );

		// These 3 lines are gonna be quite common I think.
		MainAssetBrowser.Instance?.Local.UpdateAssetList();
		MainAssetBrowser.Instance?.Local.FocusOnAsset( resultAsset );
		EditorUtility.InspectorObject = resultAsset;
	}
}
