using Sandbox.ModelDoc.Compile;
using Sandbox.ModelDoc.Document;
using System.IO;
using System.Threading;

namespace Editor.ModelDoc;

public sealed partial class ModelDocWindow
{
	private CancellationTokenSource _previewJob;
	private RealTimeUntil _previewDelay;
	private bool _previewPending;
	private bool _showingLivePreview;

	private void QueueLivePreview()
	{
		// Drag handles update immediately. Compile only after the input settles.
		_previewJob?.Cancel();
		_previewPending = true;
		_previewDelay = 0.18f;
	}

	private void CancelLivePreview()
	{
		_previewJob?.Cancel();
		_previewPending = false;
		_showingLivePreview = false;
	}

	public override void Tick()
	{
		base.Tick();
		if ( !_previewPending || _previewJob is not null || !_previewDelay )
			return;

		_previewPending = false;
		var document = _presenter.Document;
		if ( document is null )
			return;

		// The compiler resolves relative references from a source path even for in-memory builds.
		var path = document.SourcePath;
		if ( path.Length == 0 && Project.Current?.GetAssetsPath() is { } assets )
			path = Path.Combine( assets, "untitled.vmdl" );

		if ( !string.Equals( Path.GetExtension( path ), ".vmdl", StringComparison.OrdinalIgnoreCase ) )
			return;

		if ( !_presenter.IsDirty )
		{
			if ( _showingLivePreview )
			{
				_showingLivePreview = false;
				ApplyPreview( _asset?.LoadResource<Model>() );
			}
			return;
		}

		if ( !_presenter.HasErrors && (_asset is not null || EditorUtility.GetModelDocSourcePath( path ) is not null) )
			BuildLivePreview( document, path );
	}

	private async void BuildLivePreview( ModelDocDocument document, string path )
	{
		using var job = new CancellationTokenSource();
		_previewJob = job;
		_preview.SetPreviewUpdating( true );
		try
		{
			var source = _prefabs.PreviewSource( document );
			var model = await ModelDocCompiler.CreatePreviewAsync( path, source, job.Token );
			if ( job.IsCancellationRequested || !this.IsValid() || document != _presenter.Document )
				return;

			if ( model is null || model.IsError )
				throw new InvalidDataException( "The preview model could not be loaded." );

			_showingLivePreview = true;
			ApplyPreview( model );
		}
		catch ( Exception exception )
		{
			if ( job.IsCancellationRequested || !this.IsValid() )
				return;

			SetStatus( $"Preview failed: {exception.Message}" );
			Log.Warning( $"ModelDoc preview for {document.SourcePath}: {exception.Message}" );
		}
		finally
		{
			_previewJob = null;
			if ( _preview.IsValid() )
				_preview.SetPreviewUpdating( false );
		}
	}

	private void ApplyPreview( Model model )
	{
		_preview.SetModel( model, preserveView: true );
		_preview.PreviewMaterialGroup( _prefabNode ?? _presenter.SelectedNode );
		_preview.PreviewLod( _prefabNode ?? _presenter.SelectedNode );
		_morphExplorer?.Refresh();
		_compiledPreview?.Refresh();
		_boneMergeTool?.Refresh();
		_skeletonMap?.Refresh();
		UpdateStatusBar();
	}
}
