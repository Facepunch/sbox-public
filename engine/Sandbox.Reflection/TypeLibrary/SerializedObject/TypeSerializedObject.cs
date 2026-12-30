namespace Sandbox.Internal;

/// <summary>
/// An implementation of SerializedObject which uses TypeLibrary to fill out properties
/// </summary>
class TypeSerializedObject : SerializedObject
{
	public override string TypeIcon => TypeDescription?.Icon ?? base.TypeIcon;
	public override string TypeName => TypeDescription?.Name ?? base.TypeName;
	public override string TypeTitle => TypeDescription?.Title ?? base.TypeTitle;

	public override bool IsValid
	{
		// If we're targeting an IValid just ask that,
		// if target is null we're definitely invalid,
		// otherwise use base implementation that checks our parent.

		get => _targetObject switch
		{
			IValid target => target.IsValid,
			null => false,
			_ => base.IsValid
		};
	}

	/// <summary>
	/// If the object is a value type, we call a method to get the value each time before we change/update/read it.
	/// If it's a class, we fetch it once and set FetchTarget to null.
	/// </summary>
	internal Func<object> FetchTarget;
	internal TypeDescription TypeDescription;

	public TypeSerializedObject( object target, TypeDescription typeDescription, SerializedProperty parent = null )
	{
		ArgumentNullException.ThrowIfNull( target, nameof( target ) );
		ArgumentNullException.ThrowIfNull( typeDescription, nameof( typeDescription ) );

		_targetObject = target;
		TypeDescription = typeDescription;
		ParentProperty = parent;

		BuildProperties();
	}

	public TypeSerializedObject( Func<object> fetchTarget, TypeDescription typeDescription, SerializedProperty parent = null )
	{
		FetchTarget = fetchTarget;
		var target = FetchTarget();

		// only have to dynamically fetch value types 
		if ( !typeDescription.IsValueType ) FetchTarget = null;

		ArgumentNullException.ThrowIfNull( target, nameof( target ) );
		ArgumentNullException.ThrowIfNull( typeDescription, nameof( typeDescription ) );

		_targetObject = target;
		TypeDescription = typeDescription;
		ParentProperty = parent;

		BuildProperties();
	}

	internal object _targetObject;

	/// <summary>
	/// True while our copy of a value type has been written to, but not yet set on the parent.
	/// Reads use the copy until then, because fetching again would throw the change away.
	/// </summary>
	bool _pendingWrite;

	/// <summary>
	/// Call after a member writes to the target object. Keeps our copy while <paramref name="noteChanged"/>
	/// tells everyone about it, which is also what sets a value type back on its parent.
	/// </summary>
	internal void CommitWrite( Action noteChanged )
	{
		MarkPendingWrite();

		try
		{
			noteChanged();
		}
		finally
		{
			ClearPendingWrites();
		}
	}

	void MarkPendingWrite()
	{
		_pendingWrite = FetchTarget is not null;
	}

	/// <summary>
	/// Go back to fetching from the parent, here and in every object above us. Call when a change
	/// has finished propagating, even if a listener threw part way.
	/// </summary>
	void ClearPendingWrites()
	{
		for ( SerializedObject so = this; so is not null; so = so.ParentProperty?.Parent )
		{
			if ( so is TypeSerializedObject typeObject )
				typeObject._pendingWrite = false;
		}
	}

	/// <summary>
	/// Get the target object. If the target object is a value type, we'll
	/// call FetchTarget() - which should fetch the latest copy of it from
	/// the parent. 
	/// Note that by design FetchTarget is null if it's not a value type.
	/// </summary>
	internal ref object GetTargetObject()
	{
		if ( FetchTarget is not null && !_pendingWrite )
		{
			Assert.True( TypeDescription.IsValueType );
			_targetObject = FetchTarget?.Invoke();
		}

		return ref _targetObject;
	}

	int _revision;

	void BuildProperties()
	{
		_revision = TypeDescription.Revision;

		PropertyList ??= new();
		PropertyList.Clear();

		foreach ( var prop in TypeDescription.Properties.Where( x => !x.IsStatic ) )
		{
			PropertyList.Add( new TypeSerializedProperty( this, prop ) );
		}

		foreach ( var field in TypeDescription.Fields.Where( x => !x.IsStatic ) )
		{
			PropertyList.Add( new TypeSerializedField( this, field ) );
		}

		foreach ( var method in TypeDescription.Methods.Where( x => !x.IsStatic ) )
		{
			PropertyList.Add( new TypeSerializedMethod( this, method ) );
		}
	}

	public override void NoteChanged( SerializedProperty childProperty )
	{
		//log.Trace( $"Note Changed: [{this}].[{childProperty.Name}]" );

		try
		{
			if ( ParentProperty is not null )
			{
				// If the parent is a struct too, we're about to write to its copy. Get the latest one and keep
				// it until it's set on its own parent, so a listener reading it can't throw our value away.
				if ( ParentProperty.Parent is TypeSerializedObject parentObject )
				{
					parentObject.GetTargetObject();
					parentObject.MarkPendingWrite();
				}

				ParentProperty.SetValue( _targetObject, childProperty );
			}

			// The parent has our value now, so listeners can fetch it from there
			_pendingWrite = false;

			if ( childProperty is not null )
			{
				base.NoteChanged( childProperty );
			}
		}
		finally
		{
			ClearPendingWrites();
		}
	}

	public override void NotePreChange( SerializedProperty childProperty )
	{
		if ( ParentProperty is not null )
		{
			ParentProperty.NotePreChange( childProperty );
		}

		if ( childProperty is not null )
		{
			base.NotePreChange( childProperty );
		}
	}

	protected override void PrepareEnumerator()
	{
		if ( _revision != TypeDescription.Revision )
		{
			BuildProperties();
		}
	}

	/// <inheritdoc />
	public override SerializedProperty GetProperty( string name )
	{
		PrepareEnumerator();
		return base.GetProperty( name );
	}

	public override IEnumerable<object> Targets
	{
		get
		{
			yield return GetTargetObject();
		}
	}
}
