namespace Sandbox.UI;

/// <summary>A host that owns a panel tree and supplies its current context.</summary>
internal interface IPanelOwner
{
	IPanelContext PanelContext { get; }
}

/// <summary>Optional host membership and suspension, independent of scenes.</summary>
internal interface IPanelContext
{
	bool IsSuspended { get; }
	void AddPanel( Panel panel );
	void RemovePanel( Panel panel );
}

public partial class Panel
{
	IPanelOwner _owner;
	IPanelContext _indexedContext;

	internal IPanelOwner HostOwner
	{
		get => _owner ?? Parent?.HostOwner;
		set => _owner = value;
	}

	internal bool IsContextSuspended => HostOwner?.PanelContext?.IsSuspended == true;

	void UpdateContext() => SetContext( HostOwner?.PanelContext );

	// Parents tick first, so inheriting their indexed context avoids a walk to the root.
	void UpdateContextFromParent() => SetContext( _owner is not null ? _owner.PanelContext : Parent?._indexedContext );

	void SetContext( IPanelContext context )
	{
		if ( ReferenceEquals( context, _indexedContext ) ) return;
		_indexedContext?.RemovePanel( this );
		_indexedContext = context;
		_indexedContext?.AddPanel( this );
	}

	void RemoveFromContext()
	{
		_indexedContext?.RemovePanel( this );
		_indexedContext = null;
	}
}
