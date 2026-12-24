using Sandbox.Helpers;

namespace Editor.AnimGraph;

internal interface IAnimationDocument
{
	string PreviewModel { get; set; }
	string Snapshot();
	void Restore( string snapshot );
	bool Save();
}

internal sealed class AnimationDocumentSession
{
	private readonly Asset _asset;
	private readonly Func<string, IAnimationDocument> _load;
	private readonly UndoSystem _undo = new();
	private string _committed;
	private string _saved;

	public IAnimationDocument Document { get; private set; }
	public bool ReadOnly => Document is null || AssetSystem.IsCloudInstalled( _asset.Package );
	public bool CanUndo => !ReadOnly && _undo.Back.Count > 0;
	public bool CanRedo => !ReadOnly && _undo.Forward.Count > 0;
	public event Action<bool> Changed;

	public AnimationDocumentSession( Asset asset, Func<string, IAnimationDocument> load )
	{
		_asset = asset;
		_load = load;
		Document = asset.HasSourceFile ? load( asset.GetSourceFile( true ) ) : null;
		_saved = _committed = Document?.Snapshot();
		_undo.Initialize();
	}

	public bool Reload()
	{
		if ( _committed != _saved || !_asset.HasSourceFile || Document?.Snapshot() != _saved )
			return false;

		var document = _load( _asset.GetSourceFile( true ) );
		if ( document is null )
			return false;

		var snapshot = document.Snapshot();
		if ( snapshot == _saved )
			return false;

		Document = document;
		_saved = _committed = snapshot;
		_undo.Initialize();
		NotifyChanged();
		return true;
	}

	public void Commit( string name )
	{
		if ( ReadOnly )
			return;

		var before = _committed;
		var after = Document.Snapshot();
		if ( before == after )
			return;

		_committed = after;
		_undo.Insert( name, () => Restore( before ), () => Restore( after ) );
		NotifyChanged( refresh: false );
	}

	private void Restore( string snapshot )
	{
		Document.Restore( snapshot );
		_committed = Document.Snapshot();
	}

	private void NotifyChanged( bool refresh = true )
	{
		_asset.HasUnsavedChanges = !ReadOnly && _committed != _saved;
		Changed?.Invoke( refresh );
	}

	public bool Save()
	{
		if ( ReadOnly || !Document.Save() )
			return false;

		_saved = _committed = Document.Snapshot();
		NotifyChanged( refresh: false );
		return true;
	}

	public void Reset()
	{
		if ( ReadOnly )
			return;

		Restore( _saved );
		_undo.Initialize();
		NotifyChanged();
	}

	public void Undo()
	{
		if ( !CanUndo )
			return;

		_undo.Undo();
		NotifyChanged();
	}

	public void Redo()
	{
		if ( !CanRedo )
			return;

		_undo.Redo();
		NotifyChanged();
	}
}
