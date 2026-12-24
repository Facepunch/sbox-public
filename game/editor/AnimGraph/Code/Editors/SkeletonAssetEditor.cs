using Sandbox.UI;

namespace Editor.AnimGraph;

public sealed class SkeletonAssetEditor : AssetDocumentEditor
{
	private SkeletonAssetPreview _skeletonPreview;
	private SkeletonEditor _skeletonSettings;
	private SkeletonDocument.BoneMask _mask;
	private SkeletonDocument Document => Session.Document as SkeletonDocument;

	private SkeletonAssetEditor() : base( "Skeleton", "accessibility_new" ) { }

	[EditorForAssetType( "skel" )]
	public static void OpenAsset( Asset asset ) => new SkeletonAssetEditor().AssetOpen( asset );

	private protected override IAnimationDocument LoadDocument( string path ) => SkeletonDocument.Load( path );

	protected override void CreateEditor( Panel center, Panel settings )
	{
		_skeletonPreview = center.AddChild( new SkeletonAssetPreview( OnPreviewModelChanged ) );
		_skeletonSettings = new SkeletonEditor
		{
			ReadOnly = Session.ReadOnly,
			Committed = Commit,
			MaskPreviewed = OnMaskPreviewed
		};
		settings.AddChild( _skeletonSettings );
	}

	private void OnMaskPreviewed( SkeletonDocument.BoneMask mask )
	{
		_mask = mask;
		UpdatePreview();
	}

	protected override void RefreshDocument()
	{
		if ( Document is { } document )
			document.SourceSkeleton = Skeleton.Load( Asset.Path );
		_skeletonSettings.SetDocument( Asset, Document, _mask?.Name );
	}

	protected override void UpdatePreview()
	{
		_skeletonPreview.SetDocument( Document, Session.ReadOnly, Document is null ? Skeleton.Load( Asset.Path ) : Document.SourceSkeleton );
		_skeletonPreview.Weights = _mask is null ? null : _skeletonSettings.Weights?.Values;
	}

	protected override void RefreshCompiledAsset()
	{
		FinishEditing();
		OnDocumentChanged();
	}

	protected override bool ValidateDocument()
	{
		if ( Document is { } skeleton && (skeleton.Masks.Any( mask => string.IsNullOrWhiteSpace( mask.Name )
			|| (!mask.Weights.Any( weight => !string.IsNullOrWhiteSpace( weight.Bone ) )
				&& !mask.FloatChannelWeights.Any( weight => !string.IsNullOrWhiteSpace( weight.Channel ) )) )
			|| skeleton.Masks.Select( mask => mask.Name ).Distinct( StringComparer.OrdinalIgnoreCase ).Count() != skeleton.Masks.Count) )
			return ShowError( "Each mask needs a unique name and at least one weighted bone or channel before saving." );

		return true;
	}
}
