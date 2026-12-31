using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal sealed class SkeletonAssetPreview : ModelViewport
{
	private string _rootBone;
	private HashSet<string> _included;
	public IReadOnlyDictionary<string, float> Weights { get; set; }
	private readonly AnimationPreviewModelPicker _modelPicker;
	private string _modelName;

	public SkeletonAssetPreview( Action modelChanged ) : base( "Skeleton Preview" )
	{
		new PreviewOptions( this, "skeleton", PreviewOption.All & ~PreviewOption.RootMotion, true ).Build();
		_modelPicker = AddChild( new AnimationPreviewModelPicker( modelChanged ) );
	}

	public void SetDocument( SkeletonDocument document, bool readOnly, Skeleton skeleton )
	{
		_modelPicker.SetDocument( document, readOnly );
		SetPreviewModel( document?.PreviewModel );
		if ( PreviewSkeleton == skeleton && _rootBone == document?.RootBone )
			return;

		SetSkeleton( skeleton );
		_rootBone = document?.RootBone;
		_included = null;
		if ( PreviewSkeleton is null || string.IsNullOrEmpty( _rootBone ) )
			return;

		// The skeleton stores parents before their children.
		var bones = PreviewSkeleton.Bones;
		foreach ( var bone in bones )
		{
			if ( string.Equals( bone.Name, _rootBone, StringComparison.OrdinalIgnoreCase ) )
				_included = new( StringComparer.OrdinalIgnoreCase ) { bone.Name };
			else if ( bone.ParentIndex >= 0 && _included?.Contains( bones[bone.ParentIndex].Name ) == true )
				_included.Add( bone.Name );
		}
	}

	private void SetPreviewModel( string name )
	{
		if ( _modelName == name )
			return;

		_modelName = name;
		SetModel( string.IsNullOrWhiteSpace( name ) ? null : Model.Load( name ) );
		ShowBones = Options.Cookie( "bones", PreviewModel is null );
		if ( PreviewModel is null )
			FrameCamera();
	}

	protected override Color BoneColor( string bone, bool hovered )
	{
		if ( _included is not null && !_included.Contains( bone ) )
			return Color.White.WithAlpha( 0.15f );

		return Weights is null ? base.BoneColor( bone, hovered )
			: Color.Lerp( GraphColors.Red, GraphColors.Green, Weights.GetValueOrDefault( bone ) );
	}
}

internal sealed class ClipAssetPreview : ClipEditor, AssetSystem.IEventListener
{
	private readonly Asset _asset;
	private readonly AnimationPreviewModelPicker _modelPicker;
	private string _modelName;

	protected override bool AllowSkeletonPreview => true;
	protected override string NoModelHint => "Compile this clip and its skeleton to preview its animation.";

	public ClipAssetPreview( Asset asset, Action modelChanged ) : base( "Animation Clip Preview" )
	{
		_asset = asset;
		EditorEvent.Register( this );
		_modelPicker = AddChild( new AnimationPreviewModelPicker( modelChanged ) );
		UpdateSource();
	}

	public void SetDocument( ClipDocument document, bool readOnly )
	{
		_modelPicker.SetDocument( document, readOnly );
		if ( _modelName != document?.PreviewModel )
			UpdateSource();
	}

	private void UpdateSource()
	{
		_modelName = _modelPicker.Document?.PreviewModel;
		var modelName = _modelName;
		if ( string.IsNullOrWhiteSpace( modelName ) )
		{
			var skeleton = AssetSystem.FindByPath( Clip.Load( _asset.Path )?.SkeletonName );
			var document = skeleton?.HasSourceFile == true ? SkeletonDocument.Load( skeleton.GetSourceFile( true ) ) : null;
			modelName = document?.PreviewModel;
		}
		var model = string.IsNullOrWhiteSpace( modelName ) ? null : Model.Load( modelName );
		SetSource( model, _asset.Path );
		ShowBones = Options.Cookie( "bones", model is null );
	}

	public override void OnDeleted()
	{
		EditorEvent.Unregister( this );
		base.OnDeleted();
	}

	void AssetSystem.IEventListener.OnAssetChanged( Asset asset )
	{
		if ( asset != _asset && !_asset.GetReferences( false ).Contains( asset ) )
			return;

		var position = PlaybackPosition;
		var playing = IsPlaying;
		UpdateSource();
		QueueRebuild();
		ScrubTo( position );
		IsPlaying = playing;
	}
}

internal sealed class AnimationPreviewModelPicker( Action changed ) : Panel
{
	public IAnimationDocument Document { get; private set; }

	public void SetDocument( IAnimationDocument document, bool readOnly )
	{
		Style.PointerEvents = readOnly ? PointerEvents.None : PointerEvents.All;
		Style.Display = document is not null ? DisplayMode.Flex : DisplayMode.None;
		if ( Document == document )
			return;

		Document = document;
		DeleteChildren( true );
		if ( document is null )
			return;

		var serialized = EditorTypeLibrary.GetSerializedObject( document );
		serialized.OnPropertyChanged += _ => changed?.Invoke();
		var picker = UI.BaseControl.CreateFor( serialized.GetProperty( nameof( IAnimationDocument.PreviewModel ) ) );
		AddChild( picker ).Style.FlexGrow = 1;
	}
}
