using Sandbox.UI;
using Sandbox.UI.Construct;
using System.IO;
using System.Threading;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using Review = Editor.AssetPackInstall.FileReview;

namespace Editor;

/// <summary>
/// Reviews and copies one downloaded pack into the project that opened this window.
/// </summary>
public sealed partial class AssetPackInstaller : Panel
{
	readonly PanelWindow window;
	readonly Project project;
	readonly AssetPackKind kind;
	readonly string targetRoot;
	readonly Storage.QueryItem item;
	readonly HashSet<string> selected = new();
	readonly HashSet<string> replace = new();
	readonly Panel body;
	readonly Panel footer;
	readonly Panel activity;
	readonly PanelLabel status;
	readonly PanelProgressBar progress;
	readonly CancellationTokenSource lifetime = new();
	Panel trustNotice;
	AssetPackInstall pack;
	IReadOnlyList<Review> destinationReview;
	IReadOnlyList<Review> review;
	string destination;
	string warning;
	string error;
	bool busy;
	bool installed;
	bool closeRequested;

	string RootFolder => kind == AssetPackKind.EditorPack ? "Editor" : "Assets";
	string PackLabel => kind == AssetPackKind.EditorPack ? "editor pack" : "asset pack";

	internal static void Open( Project project, Storage.QueryItem item, AssetPackKind kind = AssetPackKind.AssetPack )
	{
		var window = new PanelWindow( kind == AssetPackKind.EditorPack ? "Install Editor Pack" : "Install Asset Pack", new Vector2( 500, 220 ) )
		{
			SizeToContents = true,
			Resizable = false,
			CanMaximize = false
		};
		var installer = new AssetPackInstaller( window, project, item, kind ) { Parent = window.Root };
		window.MoveToCenter();
		window.Focus();
		_ = installer.PrepareAsync();
	}

	AssetPackInstaller( PanelWindow window, Project project, Storage.QueryItem item, AssetPackKind kind )
	{
		this.window = window;
		this.project = project;
		this.kind = kind;
		this.item = item;
		targetRoot = Path.GetFullPath( kind == AssetPackKind.EditorPack ? project.GetEditorPath() : project.GetAssetsPath() );
		AddClass( "editor-window asset-workshop installer" );
		StyleSheet.Load( "/styles/assetworkshop.scss" );
		var header = Add.Panel( "header" );
		header.Add.Label( item.Title, "title" );
		header.Add.Label( project.Config.Title, "muted" );
		body = Add.Panel( "install-summary" );
		activity = Add.Panel( "install-activity" );
		status = activity.Add.Label( "", "activity-label" );
		progress = activity.AddChild<PanelProgressBar>();
		footer = Add.Panel( "footer" );
		window.OnCloseRequested = () =>
		{
			if ( !busy ) return true;
			closeRequested = true;
			ShowProgress( "Cancelling…" );
			lifetime.Cancel();
			return false;
		};
	}

	async Task PrepareAsync()
	{
		busy = true;
		error = null;
		RefreshReview();
		var token = lifetime.Token;
		try
		{
			if ( pack is null )
			{
				ShowProgress( "Checking Steam download…" );
				var cache = await item.InstallToCacheAsync( fraction =>
				{
					if ( token.IsCancellationRequested ) return;

					if ( fraction > 0 )
					{
						ShowProgress( $"Downloading from Steam… {fraction:P0}", fraction );
					}
					else
					{
						ShowProgress( "Waiting for Steam download…" );
					}
				}, token );
				token.ThrowIfCancellationRequested();
				if ( cache.Folder is null )
					throw new IOException( cache.Error ?? "Steam couldn't download this pack." );

				warning = cache.Error is not null ? $"Steam update failed ({cache.Error}). Installing will use the older cached copy."
					: Storage.NeedsUpdate( item ) ? "Steam returned an older cached copy. Installing will use that version." : null;
				ShowProgress( $"Reading {PackLabel}…" );
				pack = await AssetPackInstall.OpenAsync( cache.Folder, targetRoot, token, kind );
				destination = Path.Combine( targetRoot, pack.Root );
				selected.UnionWith( pack.Files.Select( x => x.Owner ) );
			}

			token.ThrowIfCancellationRequested();
			if ( RelativeDestination() is null )
				throw new IOException( $"Choose a folder inside this project's {RootFolder} directory." );

			ShowProgress( "Comparing project files…" );
			destinationReview = await System.Threading.Tasks.Task.Run( () => pack.Review( destination, token ), token );
			UpdateSelection();
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested ) { }
		catch ( Exception e )
		{
			review = null;
			replace.Clear();
			error = e.Message;
		}
		finally
		{
			FinishOperation();
		}
	}

	// File selection only filters this destination's snapshot. Copy rechecks the files before writing.
	void UpdateSelection()
	{
		review = destinationReview.Where( file => selected.Contains( file.Entry.Owner ) ).ToArray();
		replace.IntersectWith( review.Where( file => file.Conflict ).Select( file => file.Entry.Path ) );
	}

	int FilesToCopy => review.Count( file => file.Local is null || (file.Conflict && replace.Contains( file.Entry.Path )) );

	void ShowProgress( string message, float? fraction = null )
	{
		status.Text = message;
		progress.Fraction = fraction;
	}

	void FinishOperation()
	{
		busy = false;
		if ( !IsValid ) return;
		if ( closeRequested ) window.Dispose();
		else RefreshReview();
	}

	Panel CreateTrustNotice()
	{
		var notice = Add.Panel( "trust-notice" );
		notice.MoveAfterSibling( activity );
		notice.Add.Icon( "warning_amber", "notice-icon" );
		notice.Add.Label( "Workshop uploads are unmoderated and may contain malicious files or code. Only install packs you trust.", "notice-text" );
		return notice;
	}

	void RefreshReview()
	{
		body.DeleteChildren( true );
		footer.DeleteChildren( true );
		status.Text = error ?? "";
		body.Style.Display = !busy && pack is not null ? DisplayMode.Flex : DisplayMode.None;
		activity.Style.Display = busy || error is not null ? DisplayMode.Flex : DisplayMode.None;
		status.SetClass( "warning", !busy && error is not null );
		progress.Style.Display = busy ? DisplayMode.Flex : DisplayMode.None;
		var ready = !busy && !installed && review is not null;
		trustNotice ??= CreateTrustNotice();
		trustNotice.Style.Display = ready ? DisplayMode.Flex : DisplayMode.None;

		if ( ready )
		{
			footer.AddChild( new PanelButton( "Review files…", "folder_open", "flatbutton", OpenFileReview ) );
			footer.Add.Panel().Style.FlexGrow = 1;
		}

		footer.AddChild( new PanelButton( installed ? "Close" : "Cancel", null, "flatbutton", window.RequestClose ) );
		if ( busy )
		{
			RefreshFileReview();
			return;
		}

		if ( installed )
		{
			body.Add.Label( "Installed editable copy", "title" );
			body.Add.Label( DisplayPath(), "path" );
			footer.AddChild( new PanelButton( "Show in Asset Browser", "folder_open", "primarybutton",
				() => AssetBrowser.OpenTo( new AssetEntry( new FileInfo( destination ), null ) ) ) );
			return;
		}

		if ( pack is not null )
		{
			var target = body.Add.Panel( "row" );
			var location = target.Add.Panel( "install-location" );
			location.Add.Label( DisplayPath(), "destination-path" );
			if ( review is not null )
			{
				var files = review.Count == 1 ? "file" : "files";
				var summary = $"{review.Count:n0} {files} · {review.Sum( x => x.Size ).FormatBytes()}";
				if ( FilesToCopy == 0 ) summary += " · Nothing to copy";
				else if ( replace.Count > 0 ) summary += $" · {replace.Count:n0} to replace";

				location.Add.Label( summary, "muted" );
			}

			target.AddChild( new PanelButton( "Choose folder…", null, "flatbutton", () => _ = ChooseFolderAsync() ) );
			if ( review is not null && RelativeDestination() != pack.Root )
				body.Add.Label( kind == AssetPackKind.EditorPack
					? "Relocating this pack may require updating relative paths."
					: "Relocating this pack may require relinking authored references.", "warning" );

			if ( warning is not null ) body.Add.Label( warning, "warning" );
		}

		if ( review is null )
		{
			reviewWindow?.RequestClose();
			footer.AddChild( new PanelButton( "Retry", null, "flatbutton", () => _ = PrepareAsync() ) );
			return;
		}

		footer.AddChild( new PanelButton( "Install", "download", "primarybutton", () => _ = CopyAsync() ) { Disabled = FilesToCopy == 0 } );
		RefreshFileReview();
	}

	string DisplayPath()
	{
		var relative = RelativeDestination();
		if ( relative is null ) return destination;
		return relative == "." ? $"{RootFolder}/" : $"{RootFolder}/" + relative;
	}

	string RelativeDestination()
	{
		var relative = Path.GetRelativePath( targetRoot, destination ).Replace( '\\', '/' );
		if ( Path.IsPathRooted( relative ) || relative == ".." || relative.StartsWith( "../", StringComparison.Ordinal ) )
			return null;

		return relative;
	}

	async Task ChooseFolderAsync()
	{
		var folder = await window.PickFolder( GetPickerStartFolder() );
		if ( !IsValid || busy || installed || string.IsNullOrEmpty( folder ) ) return;
		SetDestination( folder );
	}

	string GetPickerStartFolder()
	{
		var relative = RelativeDestination();

		while ( !string.IsNullOrEmpty( relative ) )
		{
			var folder = Path.GetFullPath( relative, targetRoot );
			if ( Directory.Exists( folder ) ) return folder;

			relative = Path.GetDirectoryName( relative );
		}

		return Directory.Exists( targetRoot ) ? targetRoot : project.GetRootPath();
	}

	void SetDestination( string path )
	{
		destination = path;
		replace.Clear();
		_ = PrepareAsync();
	}

	async Task CopyAsync()
	{
		if ( busy || installed || review is null ) return;

		var total = FilesToCopy;
		if ( total == 0 ) return;

		busy = true;
		RefreshReview();
		ShowProgress( "Preparing files to install…" );
		var token = lifetime.Token;
		var completed = new Progress<int>( count =>
		{
			if ( busy && IsValid && !token.IsCancellationRequested )
				ShowProgress( $"Installing files… {count:n0} of {total:n0}", (float)count / total );
		} );
		try
		{
			await System.Threading.Tasks.Task.Run( () => pack.Copy( destination, review, replace, token, ((IProgress<int>)completed).Report ), token );
			installed = true;
			if ( kind == AssetPackKind.EditorPack )
			{
				try
				{
					await EditorUtility.Projects.EnsureEditorCompiler( project );
				}
				catch ( Exception e )
				{
					Log.Warning( e, "Couldn't initialize editor compiler after installing editor pack" );
				}
			}

			AssetBrowser.Get()?.Local.UpdateAssetList();
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested ) { }
		catch ( Exception e )
		{
			error = e.Message;
			review = null;
			replace.Clear();
		}
		finally
		{
			FinishOperation();
		}
	}

	/// <summary>
	/// Stops the download or pending file work when the editor closes the window.
	/// </summary>
	public override void OnDeleted()
	{
		lifetime.Cancel();
		lifetime.Dispose();
		base.OnDeleted();
	}
}
