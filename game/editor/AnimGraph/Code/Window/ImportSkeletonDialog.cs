using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;
using System.IO;
using System.Text.Json.Nodes;

namespace Editor.AnimGraph;

internal sealed class ImportSkeletonDialog : AnimationDialog
{
	private sealed class ImportSettings
	{
		[Property, Title( "Skeleton File" ), Editor( "animgraph.source" ), FilePath( Extension = "fbx,dmx,smd" )]
		public string SourceFilename { get; set; } = "";

		[Property, Title( "Import Scale" ), Editor( "importscale" )]
		public float Scale { get; set; } = 1f;

		[Property, Description( "Leave empty to import the whole skeleton, or name a bone to import only that hierarchy." )]
		public string RootBone { get; set; } = "";

		[Property, ResourceType( "vmdl" )]
		public string PreviewModel { get; set; } = "";
	}

	private readonly ImportSettings _settings;
	private readonly string _directory;
	private readonly string _assetsDirectory;
	private readonly UI.Label _status;
	private readonly UI.Button _import;
	private string _filePath;

	[Event( "asset.createoptions" )]
	private static void AddCreateOption( List<CreateAsset.Entry> entries )
	{
		entries.Add( new CreateAsset.Entry
		{
			Name = "Skeleton",
			Icon = "accessibility_new",
			Category = "Animation",
			Action = folder => new ImportSkeletonDialog( folder.FullName ).Show()
		} );
	}

	[Event( "asset.contextmenu", Priority = 50 )]
	private static void AddSourceOption( AssetContextMenu context )
	{
		if ( context.SelectedList.Count != 1 )
			return;

		var source = context.SelectedList[0].FileInfo.FullName;
		if ( Path.GetExtension( source ).ToLowerInvariant() is not (".fbx" or ".dmx" or ".smd") )
			return;

		context.Menu.AddOption( "Create Skeleton", "accessibility_new",
			() => new ImportSkeletonDialog( Path.GetDirectoryName( source ), source ).Show() );
	}

	public ImportSkeletonDialog( string directory, string source = "" ) : base( "Import Skeleton", "accessibility_new", new( 620, 395 ), new( 540, 330 ) )
	{
		_assetsDirectory = Path.GetFullPath( Project.Current.GetAssetsPath() );
		_directory = IsProjectAsset( directory ) ? directory : _assetsDirectory;
		_settings = new ImportSettings { SourceFilename = source };

		Body.Add.Label( "Import a skeleton from an FBX, DMX or SMD file." );
		var serialized = EditorTypeLibrary.GetSerializedObject( _settings );
		Sheet( Body, serialized, nameof( ImportSettings.SourceFilename ), nameof( ImportSettings.Scale ), nameof( ImportSettings.RootBone ), nameof( ImportSettings.PreviewModel ) );
		Body.Add.Label( "Files outside your project are copied into Assets." );
		_status = Body.Add.Label( "" );
		Actions.AddButton( "Cancel", "close", Close );
		_import = Actions.AddButton( "Import...", "file_download", Import );
		serialized.OnPropertyChanged += _ =>
		{
			HideError();
			UpdateValidation();
		};
		UpdateValidation();
	}

	private string ValidateSettings( out string source )
	{
		source = null;
		if ( string.IsNullOrWhiteSpace( _settings.SourceFilename ) )
			return "Choose a skeleton file to import.";

		try
		{
			source = AssetSystem.FindByPath( _settings.SourceFilename )?.GetSourceFile( true )
				?? Path.GetFullPath( _settings.SourceFilename, _assetsDirectory );
		}
		catch ( Exception exception ) when ( exception is ArgumentException or NotSupportedException or PathTooLongException )
		{
			return "The skeleton file path is invalid. Choose an existing FBX, DMX or SMD file.";
		}

		if ( !File.Exists( source ) || Path.GetExtension( source ).ToLowerInvariant() is not (".fbx" or ".dmx" or ".smd") )
			return "Choose an existing FBX, DMX or SMD skeleton file.";

		if ( !float.IsFinite( _settings.Scale ) || _settings.Scale <= 0 )
			return "Import scale must be positive and finite.";

		return null;
	}

	private void UpdateValidation()
	{
		var message = ValidateSettings( out _ );
		_import.Disabled = message != null;
		_import.Tooltip = message ?? "Choose where to save the new skeleton";
		_status.Text = message ?? "Ready to import.";
	}

	private async void Import()
	{
		try
		{
			var validation = ValidateSettings( out var source );
			if ( validation is not null )
			{
				ShowError( validation );
				return;
			}
			HideError();

			var suggested = _filePath ?? Path.Combine( _directory, Path.GetFileNameWithoutExtension( source ) + ".skel" );
			var path = await Host.PickSaveFile( suggested, "Skeleton|skel" );
			if ( !IsValid || string.IsNullOrWhiteSpace( path ) ) return;
			path = Path.GetFullPath( Path.HasExtension( path ) ? path : path + ".skel" );
			if ( !IsProjectAsset( path ) || !Path.GetExtension( path ).Equals( ".skel", StringComparison.OrdinalIgnoreCase ) )
			{
				ShowError( "Save the .skel skeleton inside this project's Assets folder." );
				return;
			}

			var sameAsset = string.Equals( _filePath, path, StringComparison.OrdinalIgnoreCase );
			if ( File.Exists( path ) && !sameAsset )
			{
				ShowError( "An asset already exists at this path. Choose a different name for your new skeleton." );
				return;
			}

			if ( !IsProjectAsset( source ) )
			{
				var directory = Path.Combine( Path.GetDirectoryName( path ), "source" );
				Directory.CreateDirectory( directory );
				var name = Path.GetFileNameWithoutExtension( path );
				var extension = Path.GetExtension( source );
				var destination = Path.Combine( directory, name + extension );
				for ( var index = 2; File.Exists( destination ); ++index )
					destination = Path.Combine( directory, $"{name}_{index}{extension}" );
				File.Copy( source, destination, overwrite: false );
				source = destination;
			}
			_settings.SourceFilename = Path.GetRelativePath( _assetsDirectory, source ).Replace( '\\', '/' );
			var document = new JsonObject
			{
				["_class"] = "CSkeletonDocument",
				["m_sourceFilename"] = _settings.SourceFilename,
				["m_flGlobalScale"] = _settings.Scale,
				["m_rootBoneName"] = _settings.RootBone,
				["m_previewModel"] = ResourceReference.Write( ResourceId.FromPath( _settings.PreviewModel ) )
			};
			Directory.CreateDirectory( Path.GetDirectoryName( path ) );
			if ( !Kv3Document.Write( path, document, overwrite: sameAsset ) )
			{
				ShowError( "Couldn't save the skeleton. See the console for details." );
				return;
			}
			_filePath = path;

			var asset = AssetSystem.RegisterFile( path );
			if ( asset is null || !asset.Compile( false ) )
			{
				ShowError( "The skeleton source was saved, but compilation failed. Check the console, correct the import settings and try again." );
				return;
			}

			if ( Skeleton.Load( asset.Path ) is not { IsValid: true, IsError: false, BoneCount: > 0 } skeleton )
			{
				ShowError( "The skeleton compiled but could not be loaded. Check the console for details." );
				return;
			}

			var morphChannels = ModelEditor.ModelDoc.GetMorphChannels( source, skeleton );
			if ( morphChannels.Count > 0 )
			{
				document["m_floatChannelSets"] = new JsonArray( new JsonObject
				{
					["m_ID"] = "MorphChannel",
					["m_channelIDs"] = new JsonArray( morphChannels.Select( name => JsonValue.Create( name ) ).ToArray<JsonNode>() )
				} );
				if ( !Kv3Document.Write( path, document, overwrite: true ) || !asset.Compile( false ) )
				{
					ShowError( "Couldn't save or compile the skeleton's morph channels. See the console for details." );
					return;
				}
			}

			MainAssetBrowser.Instance?.Local.OnAssetCreated( asset, path );
			asset.OpenInEditor();
			Close();
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException )
		{
			Log.Warning( exception, "AnimGraph: could not import skeleton" );
			ShowError( exception.Message );
		}
	}

	private bool IsProjectAsset( string path )
	{
		var relative = Path.GetRelativePath( _assetsDirectory, path );
		return !Path.IsPathRooted( relative ) && relative != ".." && !relative.StartsWith( $"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal );
	}
}
