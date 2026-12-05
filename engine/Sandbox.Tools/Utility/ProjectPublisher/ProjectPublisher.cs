using Sandbox.DataModel;
using Sandbox.Services;
using System;
using System.Text.Json;
using System.Threading;

namespace Editor;

public partial class ProjectPublisher
{

	public string TargetPackageIdent => Project.Config.FullIdent;

	bool IsWorkshopOnly => PublishesOnlyToWorkshop( Project );

	string ThumbnailPath => IsWorkshopOnly ? "/.publish/thumb.png" : $"/{TargetPackageIdent}/thumb.png";

	Project Project;
	public PackageManifest Manifest { get; protected set; }

	Dictionary<string, object> Meta { get; set; } = new();

	public int TotalFileCount => Manifest.Assets.Count();
	public int MissingFileCount => Manifest.Assets.Where( x => !x.Skip ).Count();
	public long MissingFileSize => Manifest.Assets.Sum( x => x.Size - x.SizeUploaded );

	public Action OnProgressChanged { get; set; }

	/// <summary>
	/// Meta that only goes in the workshop item's <c>metadata.json</c>, never to the backend - the game's menu
	/// </summary>
	static readonly HashSet<string> WorkshopOnlyMeta = ["MenuScene"];

	/// <summary>
	/// <see cref="Meta"/> as the backend gets it, without what's only for the workshop item. Null if there's none.
	/// </summary>
	Dictionary<string, object> BackendMeta()
	{
		var meta = Meta.Where( x => !WorkshopOnlyMeta.Contains( x.Key ) ).ToDictionary();
		return meta.Count > 0 ? meta : null;
	}

	public void SetMeta( string key, object obj )
	{
		Meta[key] = obj;
	}

	public static async Task<ProjectPublisher> FromAsset( Asset asset )
	{
		await asset.CompileIfNeededAsync( 60 );

		if ( asset.Publishing is null )
			return null;

		var fakeProject = asset.Publishing.CreateTemporaryProject();

		var p = new ProjectPublisher( fakeProject );
		// p.Manifest.IncludeSourceFiles = asset.Publishing.ProjectConfig.IncludeSourceFiles;
		p.Manifest.IncludeSourceFiles = false; // tony: Disabled this until we implement it in a better way
		p.SetMetaFromAsset( asset );
		await p.Manifest.BuildFrom( asset );

		// include thumbnail! The cached one if there is one - rendering a scene's loads the whole scene, which
		// stalls the editor for as long as that takes.
		var thumbFile = AssetThumbnail.GetThumbnailFile( asset, false );
		var thumb = System.IO.File.Exists( thumbFile ) ? await System.IO.File.ReadAllBytesAsync( thumbFile ) : (await asset.RenderThumb())?.GetPng();
		if ( thumb is not null )
		{
			await p.AddFile( thumb, $"/{p.TargetPackageIdent}/thumb.png" );
		}

		if ( IsWorkshopAsset( asset ) )
		{
			p.WorkshopType = asset.Publishing.PackageType();
			p.WorkshopAsset = asset;
		}

		return p;
	}

	/// <summary>
	/// Return true if we're not opposed to publishing this project
	/// </summary>
	public static bool CanPublish( Project project ) => project.Config.Type != "mount";

	public static async Task<ProjectPublisher> FromProject( Project project, bool previewOnly = false, CancellationToken cancel = default )
	{
		if ( !CanPublish( project ) )
			throw new InvalidOperationException( "Mount projects ship with the game and can't be published." );

		// library
		if ( project.IsSourcePublish() )
		{
			var p = new ProjectPublisher( project );
			await p.GenerateSourceManifest();
			return p;
		}

		if ( project.ProjectSourceObject is Asset asset )
		{
			return await FromAsset( asset );
		}

		// game
		{
			var p = new ProjectPublisher( project );
			await p.GenerateAssetManifest( cancel: cancel, previewOnly: previewOnly );
			p.WorkshopType = WorkshopTypeFor( project );
			return p;
		}
	}

	/// <summary>
	/// Fetch a list of game settings to be added to the project's metadata
	/// </summary>
	/// <param name="assemblies"></param>
	/// <returns></returns>
	public List<GameSetting> GetGameSettings( CompilerOutput[] assemblies )
	{
		var library = EditorUtility.CreateTypeLibrary( assemblies );
		var vars = library.GetMembersWithAttribute<ConVarAttribute>()
			.Where( x => x.Attribute is not ConCmdAttribute && x.Attribute.Flags.HasFlag( ConVarFlags.GameSetting ) );

		var list = new List<GameSetting>();

		foreach ( var cvar in vars )
		{
			var e = new GameSetting( cvar.Attribute.Name, cvar.Member.Title, cvar.Member.Group );

			if ( e.Min != 0f )
			{
				e.Min = cvar.Attribute.Min;
			}

			if ( e.Max != 0f )
			{
				e.Max = cvar.Attribute.Max;
			}

			// Ranged values (min, max, step size)
			var clampAttribute = cvar.Member.Attributes.OfType<RangeAttribute>().FirstOrDefault();
			if ( clampAttribute is not null )
			{
				e.Min = clampAttribute.Min;
				e.Max = clampAttribute.Max;
			}

			var stepAttribute = cvar.Member.Attributes.OfType<StepAttribute>().FirstOrDefault();
			if ( stepAttribute is not null )
			{
				e.Step = stepAttribute.Step;
			}

			// Default values
			if ( cvar.Member.GetCustomAttribute<DefaultValueAttribute>() is { } defaultAttribute )
			{
				e.Default = defaultAttribute.Value.ToString();
			}
			else
			{
				e.Default = "0";
			}

			// Enum values (for dropdown properties)
			if ( cvar.Member is PropertyDescription prop && prop.PropertyType.IsEnum )
			{
				e.Options = new();
				foreach ( var entry in library.GetEnumDescription( prop.PropertyType ) )
				{
					e.Options.Add( new GameSetting.Option( entry.Name, entry.Icon ) );
				}
			}

			list.Add( e );
		}

		return list;
	}

	ProjectPublisher( Project project )
	{
		Project = project;
		Manifest = new PackageManifest { WorkshopOnly = IsWorkshopOnly };

		//
		// Copy stored metadata over
		//
		project.Config.Metadata ??= new();
		foreach ( var e in project.Config.Metadata )
		{
			Meta[e.Key] = e.Value;
		}

		Meta["Resources"] = project.Config.Resources ?? "";
	}

	/// <summary>
	/// Build a list of files to upload for this version. Return false if errors that would prevent the upload.
	/// </summary>
	async Task GenerateAssetManifest( IProgress progress = null, CancellationToken cancel = default, bool previewOnly = false )
	{
		await Manifest.BuildFromAssets( Project, progress, cancel, previewOnly: previewOnly );
	}

	/// <summary>
	/// Build a list of files to upload for this version. Return false if errors that would prevent the upload.
	/// </summary>
	async Task GenerateSourceManifest( IProgress progress = null, CancellationToken cancel = default )
	{
		await Manifest.BuildFromSource( Project, progress, cancel );
	}

	void FinishAddingFiles()
	{
		Meta["CodePackageReferences"] = Manifest.CodePackageReferences.ToArray();

		if ( WorkshopType == "map" )
			Meta.Remove( "PackageReferences" );
	}

	/// <summary>
	/// Mount projects and projects with the whitelist disabled (standalone only) can't be published
	/// </summary>
	void ThrowIfWhitelistDisabled()
	{
		if ( !CanPublish( Project ) )
			throw new InvalidOperationException( "Mount projects ship with the game and can't be published." );

		if ( Project.Config.IsStandaloneOnly )
			throw new InvalidOperationException( $"This project has the whitelist disabled (Disable Whitelist in Project Settings > Game Exporting), so it can't be published to {Global.BackendTitle}." );
	}

	/// <summary>
	/// Publish a new revision
	/// </summary>
	public async Task Publish( IProgress progress = null, CancellationToken cancel = default )
	{
		Manifest.RequireUploadManifest();
		ThrowIfWhitelistDisabled();

		await TryWorkshopUpload();

		if ( HasWorkshopUpload )
		{
			await PublishToWorkshop( cancel );

			if ( IsWorkshopOnly )
				return;

			// Only once the workshop has the files - if Steam turned us down, the backend never hears about it
			await UploadFiles();

			if ( Manifest.Assets.Any( x => !x.Skip ) )
				throw new System.Exception( $"Couldn't upload the files that stay on {Global.BackendTitle}, the console has more about why." );
		}

		if ( !await PostManifest( Manifest, progress, cancel ) )
			throw new System.Exception( "The backend didn't accept the new revision, the console has more about why." );
	}

	/// <summary>
	/// Prepare the Workshop files and, for projects with a backend package, check which backend files need uploading.
	/// </summary>
	public async Task PrePublish( CancellationToken cancellationToken = default )
	{
		Manifest.RequireUploadManifest();
		FinishAddingFiles();
		ThrowIfWhitelistDisabled();

		if ( Manifest.Assets.Count == 0 )
		{
			return;
		}

		//
		// lowercase all relative paths if we're not a source project
		//
		if ( !Project.IsSourcePublish() )
		{
			foreach ( var file in Manifest.Assets )
			{
				file.Name = file.Name.ToLowerInvariant();
			}
		}

		// Before the backend gets anything, so a problem with the workshop item shows up first
		await CheckWorkshopItem();

		// After lowercasing, the workshop item's files are laid out by these names
		MoveFilesToWorkshop();

		if ( IsWorkshopOnly )
			return;

		var publish = new PublishManifest
		{
			Assets = Manifest.Assets.Select( x => new ManifestFile( x.Name, x.Size, x.Hash ) ).ToArray(),
			Title = "",
			Description = "",
			Publish = false,
			Meta = BackendMeta() is { } meta ? JsonSerializer.Serialize( meta ) : null,
			EngineApi = Sandbox.Engine.Protocol.Api
		};

		publish.Config = new ManifestConfig
		{
			Title = Project.Config.Title,
			Type = Project.Config.Type,
			Org = Project.Config.Org,
			Ident = Project.Config.Ident,
			Schema = Project.Config.Schema,
			PackageReferences = Project.Config.PackageReferences?.ToList() ?? new(),
			EditorReferences = Project.Config.EditorReferences?.ToList() ?? new(),
		};

		PublishManifestResult result = default;

		try
		{
			result = await Backend.Package.PublishManifest( publish );
		}
		catch ( Refit.ApiException e )
		{
			Log.Warning( $"PublishManifest: {e.StatusCode} - {e.Content}" );
			return;
		}
		catch ( InvalidOperationException e )
		{
			//await Progress.StatementAsync( "Manifest Problem", $"Backend reported: " + ex.Message );
			Log.Warning( e, $"Project publish preparation failed for {publish.Config.Type}" );
			throw;
		}

		if ( result.Status is null )
		{
			Log.Warning( "Addon upload preparation failed: API Error." );
			throw new System.Exception( "Api Error, no result" );
		}

		if ( result.Status == "OK" )
		{
			for ( int i = 0; i < Manifest.Assets.Count; i++ )
			{
				var e = Manifest.Assets[i];
				e.Skip = true;
				e.SizeUploaded = e.Size;
				Manifest.Assets[i] = e;
			}

			return;
		}

		//
		// It wants some files
		//
		if ( result.Status == "upload" )
		{
			List<ProjectFile> downloadList = new();

			for ( int i = 0; i < Manifest.Assets.Count; i++ )
			{
				Manifest.Assets[i].Skip = true;
				Manifest.Assets[i].SizeUploaded = Manifest.Assets[i].Size;
			}

			foreach ( var file in result.Files )
			{
				var projectFile = Manifest.Assets.Where( x => string.Equals( x.Name, file, StringComparison.OrdinalIgnoreCase ) ).FirstOrDefault();
				if ( projectFile is null )
				{
					Log.Warning( $"Upload failed - couldn't find local file '{file}'!" );
					continue;
				}

				// upload this file!
				projectFile.Skip = false;
				projectFile.SizeUploaded = 0;
			}

			return;
		}

		throw new System.Exception( $"Unhandled status: {result}" );
	}

	async Task<bool> PostManifest( PackageManifest manifest, IProgress progress, CancellationToken cancellationToken )
	{
		if ( Project.Config.IsStandaloneOnly )
			return false;

		if ( manifest.Assets.Count == 0 )
			throw new System.ArgumentException( "No files" );

		var publish = new PublishManifest
		{
			Assets = Manifest.Assets.Select( x => new ManifestFile( x.Name, x.Size, x.Hash ) ).ToArray(),
			Title = string.IsNullOrWhiteSpace( manifest.Summary ) ? "Untitled Version" : manifest.Summary,
			Description = manifest.Description,
			Publish = true,
			Meta = BackendMeta() is { } meta ? Json.Serialize( meta ) : null,
			EngineApi = Sandbox.Engine.Protocol.Api,
			VerifyCompile = Project.Config.Type == "game"
		};

		publish.Config = new ManifestConfig
		{
			Title = Project.Config.Title,
			Type = Project.Config.Type,
			Org = Project.Config.Org,
			Ident = Project.Config.Ident,
			Schema = Project.Config.Schema,
			PackageReferences = Project.Config.PackageReferences?.ToList() ?? new(),
			EditorReferences = Project.Config.EditorReferences?.ToList() ?? new(),
		};

		PublishManifestResult result = default;

		try
		{
			result = await Backend.Package.PublishManifest( publish );

			// The backend compiles the code before the revision goes live, holding each post for a while - keep
			// posting until it's done. It gives up on its side and publishes anyway if its compiler is stuck.
			while ( result.Status == "compiling" )
			{
				progress?.SetProgressMessage( "Compiling on the server" );
				await Task.Delay( CompileRetryDelay, cancellationToken );
				result = await Backend.Package.PublishManifest( publish );
			}
		}
		catch ( Refit.ApiException e ) when ( e.StatusCode == System.Net.HttpStatusCode.BadRequest && ReadError( e.Content ) is { } error )
		{
			// The backend's reason, such as the code not compiling on the server - the errors are in the detail
			Log.Warning( $"PublishManifest: {error.Summary}\n{error.Detail}" );
			throw new System.Exception( string.IsNullOrWhiteSpace( error.Detail ) || error.Detail == error.Summary ? error.Summary : $"{error.Summary}\n\n{FirstLines( error.Detail, 20 )}" );
		}
		catch ( Refit.ApiException e )
		{
			Log.Warning( $"PublishManifest: {e.StatusCode} - {e.Content}" );
			return false;
		}
		catch ( InvalidOperationException )
		{
			//await Progress.StatementAsync( "Manifest Problem", $"Backend reported: " + ex.Message );
			return false;
		}

		if ( result.Status is null )
		{
			Log.Error( $"Api Error" );
			return false;
		}

		if ( result.Status == "OK" )
		{
			return true;
		}

		Log.Error( $"Unhandled status: {result.Status}" );

		if ( result.Files is not null )
		{
			Log.Warning( $"Need Files: {string.Join( ", ", result.Files )}" );
		}

		return false;

	}

	/// <summary>
	/// How long to wait before posting the manifest again while the backend compiles. It holds each post ~20s itself.
	/// </summary>
	static readonly TimeSpan CompileRetryDelay = TimeSpan.FromSeconds( 10 );

	record struct BackendError( string Summary, string Detail );

	/// <summary>
	/// The <c>{ Summary, Detail }</c> the backend answers a bad request with, or null if that's not what it sent.
	/// </summary>
	static BackendError? ReadError( string content )
	{
		try
		{
			var error = JsonSerializer.Deserialize<BackendError>( content ?? "", new JsonSerializerOptions { PropertyNameCaseInsensitive = true } );
			return string.IsNullOrWhiteSpace( error.Summary ) ? null : error;
		}
		catch ( JsonException )
		{
			return null;
		}
	}

	static string FirstLines( string text, int count )
	{
		var lines = text.Split( '\n' );
		return lines.Length <= count ? text : string.Join( '\n', lines.Take( count ) ) + $"\n... and {lines.Length - count} more lines, the console has them all";
	}

	void SetMetaFromAsset( Asset asset )
	{
		SetMeta( "PrimaryAsset", asset.Path );

		if ( asset.AssetType == AssetType.Model )
		{
			var model = Model.Load( asset.Path );

			SetMeta( "ModelMetaVersion", 1 );

			SetMeta( "RenderMins", model.RenderBounds.Mins );
			SetMeta( "RenderMaxs", model.RenderBounds.Maxs );

			SetMeta( "PhysicsMins", model.PhysicsBounds.Mins );
			SetMeta( "PhysicsMaxs", model.PhysicsBounds.Maxs );

			SetMeta( "BoneCount", model.BoneCount );
			SetMeta( "MeshCount", model.MeshCount );
			SetMeta( "AttachmentCount", model.Attachments.Count );
			SetMeta( "BodyPartCount", model.Parts.Count );
		}

		SetMeta( "AssetType", asset.AssetType.FriendlyName );
		SetMeta( "AssetTypeExtension", asset.AssetType.FileExtension );
		SetMeta( "AssetTypeIsGameResource", asset.AssetType.IsGameResource );
		SetMeta( "AssetTypeCategory", asset.AssetType.Category );
		SetMeta( "AssetTypeTarget", asset.AssetType.ResourceType?.FullName );
		SetMeta( "AssetTypeIsSimple", asset.AssetType.IsSimpleAsset );
		SetMeta( "AssetTypeHasDependencies", asset.AssetType.HasDependencies );
	}

	public async Task UploadFiles()
	{
		Manifest.RequireUploadManifest();
		// upload
		var uploads = Manifest.Assets.Where( x => !x.Skip ).ToArray();

		var tasks = new List<Task>();

		foreach ( var up in uploads )
		{
			var t = UploadFile( up );

			tasks.Add( t );

			//
			// max 8 uploads at the same time then wait for one to complete
			//
			while ( tasks.Count > 8 )
			{
				var completed = await Task.WhenAny( tasks );
				await completed;
				tasks.Remove( completed );
			}
		}

		await Task.WhenAll( tasks.ToArray() );
	}


	async Task UploadFile( ProjectFile file )
	{
		file.SizeUploaded = 1;

		if ( file.Contents is not null )
		{
			var r = await Project.Package.UploadFile( file.Contents, file.Name, p => { file.SizeUploaded = p.ProgressBytes; TriggerProgessChanged(); } );
			if ( r ) file.Skip = true;
		}
		else if ( file.AbsolutePath is not null )
		{
			var r = await Project.Package.UploadFile( file.AbsolutePath, file.Name, p => { file.SizeUploaded = p.ProgressBytes; TriggerProgessChanged(); } );
			if ( r ) file.Skip = true;
		}
		else
		{
			Log.Warning( $"Unable to upload {file.Name} - has no content defined!" );
		}

		TriggerProgessChanged();
	}

	/// <summary>
	/// Manually add a file to the manifest
	/// </summary>
	public Task AddFile( byte[] contents, string relativePath )
	{
		return Manifest.AddFile( contents, relativePath );
	}

	/// <summary>
	/// Manually add a file to the manifest
	/// </summary>
	public Task AddFile( string contents, string relativePath )
	{
		return Manifest.AddTextFile( contents, relativePath );
	}

	/// <summary>
	/// Was the package's thumb picked for this publish, rather than rendered from its asset?
	/// </summary>
	bool ThumbnailChosen;

	/// <summary>
	/// Use this image as the package's thumb instead of the one rendered from its asset - the middle of it, cut
	/// square (<see cref="CropToSquare"/>). Any image a <see cref="Bitmap"/> can read - it goes up as a png. Before
	/// <see cref="PrePublish"/>, so it's uploaded.
	/// </summary>
	public Task SetThumbnail( byte[] image )
	{
		using var bitmap = Bitmap.CreateFromBytes( image ) ?? throw new ArgumentException( "Couldn't read the thumbnail image" );
		using var square = CropToSquare( bitmap );

		var name = ThumbnailPath;
		Manifest.Assets.RemoveAll( x => string.Equals( x.Name, name, StringComparison.OrdinalIgnoreCase ) );
		ThumbnailChosen = true;

		return AddFile( square.ToPng(), name );
	}

	/// <summary>
	/// If the code is referencing a package - we can add it to the manifest using this.
	/// </summary>
	public Task AddCodePackageReference( string package )
	{
		return Manifest.AddCodePackageReference( package );
	}

	RealTimeSince timeSinceTrigger;

	void TriggerProgessChanged()
	{
		// Nobody's listening - workshop publishes upload their manifest without a page showing it
		if ( OnProgressChanged is not { } changed )
			return;

		if ( timeSinceTrigger <= (1.0f / 30.0f) )
			return;

		timeSinceTrigger = 0;
		MainThread.Queue( changed );
	}

	/// <summary>
	/// Get access to the files within the manifest
	/// </summary>
	public IEnumerable<ProjectFile> Files => Manifest.Assets;

	/// <summary>
	/// Allows to set information on the revision - for future reference
	/// </summary>
	public void SetChangeDetails( string change, string detail )
	{
		Manifest.Summary = change;
		Manifest.Description = detail;
	}

	/// <summary>
	/// Return true if we're not opposed to publishing this asset
	/// </summary>
	public static bool CanPublishFile( Asset a )
	{
		// Assets marked as 'EditorOnly' will not be uploaded when the project type of the current project is not 'library'
		if ( Project.Current.Package.TypeName != "library" && a.AssetType.Flags.HasFlag( AssetTypeFlags.EditorOnly ) ) return false;

		// Core/base shaders should never be uploaded
		if ( a.AbsolutePath.Contains( "/core/shaders/", StringComparison.OrdinalIgnoreCase ) ) return false;

		return true;
	}

	/// <summary>
	/// Try to upload this asset as a workshop file. We need to do this with some assets because we want
	/// to publish them as paid steam inventory items - so they need to have a connection.
	/// </summary>
	async Task TryWorkshopUpload()
	{
		var asset = EditorUtility.GetAssetFromProject( Project );
		if ( asset is null ) return;

		// only clothing uploads to workshop for now
		if ( !asset.TryLoadResource<Clothing>( out var clothing ) )
			return;

		await WorkshopUtils.UploadAsset( asset );

		// look up the workshop id
		if ( asset.MetaData.Get( "WorkshopId", 0UL ) is var id && id != 0 )
		{
			// Publish this info with the asset
			SetMeta( "WorkshopId", id );

			if ( WorkshopUtils.NeedsLegalAgreement() )
			{
				PromptLegalAgreement( id );
			}
		}
	}

	internal static void PromptLegalAgreement( ulong id )
	{
		var popup = new PopupDialogWidget( "paid" );

		popup.FixedWidth = 650;
		popup.WindowTitle = "Workshop Legal Agreement Needs Acceptance";

		popup.MessageLabel.Text = $"If you're interested in monetizing your workshop item, You will need to agree to the latest Legal Agreement on Steam before finalizing revenue sharing percentages.";

		popup.ButtonLayout.Spacing = 4;
		popup.ButtonLayout.AddStretchCell();

		popup.ButtonLayout.Add( new Button.Primary( "Open in Web", "open_in_new" )
		{
			Clicked = () =>
			{
				EditorUtility.OpenFolder( Storage.GetWorkshopUrl( id ) );
				popup.Destroy();
			}
		} );

		popup.ButtonLayout.Add( new Button( "Ignore", "highlight_off" )
		{
			Clicked = () =>
			{
				popup.Destroy();
			}
		} );

		popup.SetModal( true, true );
		popup.Hide();
		popup.Show();
	}

}
