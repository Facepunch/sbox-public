using Sandbox.Mounting;
using System.IO;

namespace Editor.AssetPickers;

/// <summary>
/// An asset browser allowing the user to pick a single asset.
/// Supports limiting display to only certain asset types.
/// </summary>
public class GenericPicker : AssetPicker
{
	/// <summary>
	/// Internal asset browser.
	/// </summary>
	public LocalAssetBrowser AssetBrowser { get; protected set; }

	/// <summary>
	/// Internal cloud browser.
	/// </summary>
	public CloudAssetBrowser CloudBrowser { get; protected set; }

	/// <summary>
	/// Internal mounts browser.
	/// </summary>
	public MountsAssetBrowser MountsBrowser { get; protected set; }

	/// <summary>
	/// Internal Workshop map browser. Only map pickers have one.
	/// </summary>
	public WorkshopMapBrowser WorkshopBrowser { get; protected set; }

	/// <summary>
	/// The picked assets.
	/// </summary>
	public List<Asset> Assets { get; protected set; }

	internal Button ConfirmButton;
	Button CancelButton;

	public GenericPicker( Widget parent, List<AssetType> assetTypes, PickerOptions options ) : base( parent, null, options )
	{
		Window.Size = new Vector2( 1280, 720 );
		Window.SetModal( true );
		Window.MinimumSize = 200;
		Window.MaximumSize = 10000;
		Window.Title = $"Select {string.Join( ", ", assetTypes?.Select( x => x.FriendlyName ) ?? new List<string>() )} - Asset Picker";
		Window.StatusBar = new StatusBar( this );

		Window.StateCookie = "AssetPicker";
		Window.RestoreFromStateCookie();

		Layout = Layout.Column();
		CreateUI( assetTypes );
	}

	internal DockManager DockManager;

	void CreateUI( List<AssetType> assetTypes )
	{
		DockManager = new DockManager( this );

		AssetBrowser = new LocalAssetBrowser( DockManager, assetTypes, Options.HideTextureSourceImages );
		AssetBrowser.WindowTitle = "Asset Browser";
		AssetBrowser.SetWindowIcon( "folder" );

		AssetBrowser.OnAssetHighlight += Highlight;
		AssetBrowser.OnAssetsHighlight += Highlight;
		AssetBrowser.OnAssetSelected += ( a ) => Select();
		AssetBrowser.OnHighlight += Highlight;
		AssetBrowser.MultiSelect = Options.EnableMultiselect;
		DockManager.AddDock( "Asset Browser", "folder", AssetBrowser, DockArea.Center ).Locked = true;

		// Maps come from the Workshop, not the cloud
		var isMapPicker = assetTypes?.Contains( AssetType.MapFile ) ?? false;

		if ( Options.EnableCloud && !isMapPicker )
		{
			CloudBrowser = new CloudAssetBrowser( DockManager, assetTypes );
			CloudBrowser.WindowTitle = "Cloud Browser";
			CloudBrowser.SetWindowIcon( "cloud_download" );

			CloudBrowser.OnPackageHighlight = HighlightPackage;
			CloudBrowser.OnPackageSelected = ( a ) => Select();
			CloudBrowser.MultiSelect = Options.EnableMultiselect;
			DockManager.AddDock( "Cloud Browser", "cloud_download", CloudBrowser, DockArea.Center ).Locked = true;
		}

		if ( isMapPicker )
		{
			WorkshopBrowser = new WorkshopMapBrowser( DockManager );
			WorkshopBrowser.WindowTitle = "Workshop";
			WorkshopBrowser.SetWindowIcon( "public" );

			WorkshopBrowser.OnMapHighlight = ( map ) => ConfirmButton.Enabled = map is not null;
			WorkshopBrowser.OnMapSelected = ( map ) => Select();
			DockManager.AddDock( "Workshop", "public", WorkshopBrowser, DockArea.Center ).Locked = true;
		}

		if ( Options.EnableMounts )
		{
			MountsBrowser = new MountsAssetBrowser( DockManager, assetTypes );
			MountsBrowser.WindowTitle = "Mounts";
			MountsBrowser.SetWindowIcon( "museum" );

			MountsBrowser.OnAssetHighlight += Highlight;
			MountsBrowser.OnAssetsHighlight += Highlight;
			MountsBrowser.OnAssetSelected += ( a ) => Select();
			MountsBrowser.OnHighlight += Highlight;
			MountsBrowser.MultiSelect = Options.EnableMultiselect;
			DockManager.AddDock( "Mounts", "museum", MountsBrowser, DockArea.Center ).Locked = true;
		}

		Layout.Add( DockManager, 1 );
		Layout.AddSeparator();

		var bottom = Layout.AddRow();
		bottom.Spacing = 10;
		bottom.Margin = 10;
		bottom.AddStretchCell();

		ConfirmButton = bottom.Add( new Button.Primary( "Select" ) );
		ConfirmButton.Enabled = false;
		ConfirmButton.Clicked = Select;

		CancelButton = bottom.Add( new Button( "Cancel" ) );
		CancelButton.Enabled = true;
		CancelButton.Clicked = Close;
	}

	public override void SetSelection( Asset asset )
	{
		if ( asset is null )
		{
			DockManager.RaiseDock( "Asset Browser" );
			AssetBrowser.NavigateTo( Project.Current.GetAssetsPath() );
			return;
		}

		Package package = asset?.Package;
		if ( package is not null )
		{
			SetSelection( package );
		}
		else if ( MountsBrowser is not null && MountUtility.IsMountPath( asset.Path ) )
		{
			DockManager.RaiseDock( "Mounts" );
			MountsBrowser.FocusOnAsset( asset );
		}
		else
		{
			DockManager.RaiseDock( "Asset Browser" );
			AssetBrowser.FocusOnAsset( asset );
		}
	}

	/// <summary>
	/// Starts an editable search across local assets, including the engine's built-in assets.
	/// </summary>
	public override void SetSearchText( string value )
	{
		if ( string.IsNullOrWhiteSpace( value ) )
			return;

		DockManager.RaiseDock( "Asset Browser" );
		AssetBrowser.Search.Clear();
		AssetBrowser.Search.Value = value;
		AssetBrowser.NavigateTo( new EverythingLocation() );
	}

	public override void SetSelection( Package package )
	{
		if ( package is null || CloudBrowser is null )
			return;

		DockManager.RaiseDock( "Cloud Browser" );
		CloudBrowser.Search.Value += $" {package.FullIdent}";
		CloudBrowser.FocusOnPackage( package );
	}

	public override void SetSelection( ulong workshopId )
	{
		if ( WorkshopBrowser is null )
		{
			SetSelection( (Asset)null );
			return;
		}

		DockManager.RaiseDock( "Workshop" );
	}

	void Select()
	{
		if ( WorkshopBrowser?.Visible ?? false )
		{
			if ( WorkshopBrowser.SelectedMap is not { } map )
				return;

			OnWorkshopItemPicked?.Invoke( map.Id );
			Window.Close();
			return;
		}

		AssetBrowser browser = AssetBrowser.Visible ? AssetBrowser : (MountsBrowser?.Visible ?? false) ? MountsBrowser : null;

		if ( browser is not null )
		{
			var assets = browser.GetSelected<AssetEntry>().Select( x => x.Asset ).ToList();

			if ( !IsSelectionValid( assets ) )
				return;

			Submit( assets.ToArray() );
		}
		else if ( CloudBrowser?.Visible ?? false )
		{
			Package package = CloudBrowser.GetSelected<PackageEntry>().FirstOrDefault().Package;
			if ( package is not null )
			{
				Submit( package );
			}
		}
		else
		{
			Window.Close();
		}
	}


	bool IsSelectionValid( List<Asset> assets ) => assets.TrueForAll( IsSelectionValid );

	bool IsSelectionValid( Asset asset )
	{
		// If no asset types are selected, allow anything to be selected
		if ( AssetBrowser.FilterAssetTypes?.Count == 0 )
		{
			return true;
		}

		if ( asset is null )
		{
			return false;
		}

		if ( !AssetBrowser.FilterAssetTypes?.Contains( asset.AssetType ) ?? false )
		{
			return false;
		}

		return true;
	}

	bool IsSelectionValid( Package package )
	{
		if ( package is null )
			return false;

		var primaryAssetName = package.GetCachedMeta<string>( "PrimaryAsset" );
		string ext = Path.GetExtension( primaryAssetName )?.TrimStart( '.' );
		var types = AssetBrowser.FilterAssetTypes;
		return types is null || types.Any( type => type.FileExtensions.Contains( ext, StringComparer.OrdinalIgnoreCase ) );
	}

	void Highlight( Asset a )
	{
		bool isValid = IsSelectionValid( a );
		if ( isValid )
		{
			Assets = new List<Asset>() { a };
			OnAssetHighlighted?.Invoke( Assets.ToArray() );
			ConfirmButton.Enabled = isValid;
			BindSystem.Flush();
		}

		EditorUtility.PlayAssetSound( a );

		ConfirmButton.Enabled = isValid;
	}

	void Highlight( Asset[] a )
	{
		var assets = new List<Asset>( a );
		bool isValid = IsSelectionValid( assets );
		if ( isValid )
		{
			Assets = assets;
			OnAssetHighlighted?.Invoke( Assets.ToArray() );
			BindSystem.Flush();
		}

		ConfirmButton.Enabled = isValid;
	}

	void Highlight( IEnumerable<IAssetListEntry> entries )
	{
		if ( entries.Any( x => x is not AssetEntry ) )
		{
			// not something we can pick
			ConfirmButton.Enabled = false;
		}
	}

	async void HighlightPackage( Package package )
	{
		ConfirmButton.Enabled = false;

		if ( AssetSystem.CanCloudInstall( package ) )
		{
			Asset a;
			try
			{
				a = await AssetSystem.InstallAsync( package.FullIdent );
			}
			catch ( AggregateException ex )
			{
				Log.Error( ex, $"Failed to install package: {package.FullIdent}" );
				return;
			}

			if ( !IsValid ) return;

			if ( a is not null )
			{
				EditorUtility.PlayAssetSound( a );

				Assets = new List<Asset>() { a };
				OnAssetHighlighted?.Invoke( Assets.ToArray() );
			}
		}

		package = await Package.FetchAsync( package.FullIdent, false );
		if ( !IsValid ) return;

		ConfirmButton.Enabled = IsSelectionValid( package );
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		base.OnKeyPress( e );

		if ( e.Key == KeyCode.Escape )
		{
			Close();
		}
	}

	/// <summary>
	/// Called from native to open an asset picker
	/// </summary>
	[Event( "assetsystem.openpicker" )]
	static void OpenAssetPicker( AssetSystem.AssetPickerParameters parameters )
	{
		// TODO: Maybe should pass a parent widget which would be the callback listener?
		AssetPicker picker = null;

		var options = new PickerOptions()
		{
			EnableCloud = parameters.ShowCloudAssets,
			AdditionalTypes = parameters.FilterAssetTypes
		};

		if ( parameters.FilterAssetTypes.Select( x => x.ResourceType ).Distinct().Where( x => x != null ).Count() == 1 )
		{
			picker = Create( parameters.ParentWidget, parameters.FilterAssetTypes[0], options );
		}
		else
		{
			picker = new GenericPicker( parameters.ParentWidget, parameters.FilterAssetTypes, options );
		}

		if ( picker is GenericPicker )
		{
			var gp = picker as GenericPicker;

			// parameters.ViewMode is 0 for list, 1 for grid, try to preserve icon size from the asset browser cookie
			if ( (parameters.ViewMode == 0 && gp.AssetBrowser.ViewModeType != AssetListViewMode.List) ||
				(parameters.ViewMode == 1 && gp.AssetBrowser.ViewModeType == AssetListViewMode.List) )
			{
				gp.AssetBrowser.ViewModeType = (AssetListViewMode)parameters.ViewMode;
			}

		}

		picker.OnAssetPicked = parameters.AssetSelectedCallback;

		//
		// Native can pass down a title which it also wants to use as a settings key
		//
		if ( !string.IsNullOrEmpty( parameters.Title ) )
		{
			picker.Title = parameters.Title;
			// TODO: Use the title as the AssetBrowser cookie (does it make sense for the window StateCookie too?)
		}

		picker.Show();

		//
		// Focus on the initial asset if we have one ( e.g whatever the current asset already is )
		// Do this after the window is shown so it can scroll properly
		//
		picker.SetSelection( parameters.InitialSelectedAsset );
		picker.SetSearchText( parameters.InitialSearchText );
	}
}
