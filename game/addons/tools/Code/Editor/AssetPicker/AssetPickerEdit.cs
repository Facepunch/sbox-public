namespace Editor;

/// <summary>
/// Previews picker selections as one property edit and restores each original value on cancel or failure.
/// </summary>
internal sealed class AssetPickerEdit
{
	internal int Version { get; private set; }

	// An older image load must finish without applying its result over a newer selection.
	internal int NextVersion() => ++Version;

	internal void Bind<T>( AssetPicker picker, SerializedProperty property, Func<Asset[], int, Task<bool>> apply )
	{
		var originals = property.MultipleProperties.Select( p => (Property: p, Value: p.GetValue<T>()) ).ToArray();
		var version = NextVersion();
		var finished = false;
		property.Parent?.NoteStartEdit( property );

		void RestorePreview()
		{
			foreach ( var (original, value) in originals )
			{
				if ( original.IsValid && !EqualityComparer<T>.Default.Equals( original.GetValue<T>(), value ) )
					original.SetValue( value );
			}
		}

		picker.OnAssetHighlighted = assets =>
		{
			if ( finished || version != Version ) return;

			version = NextVersion();
			_ = apply( [assets.FirstOrDefault()], version );
		};

		picker.OnAssetPicked = async assets =>
		{
			if ( finished || version != Version ) return;

			finished = true;
			version = NextVersion();
			var applied = false;
			try
			{
				applied = await apply( assets, version );
			}
			finally
			{
				if ( !applied && version == Version )
					RestorePreview();

				property.Parent?.NoteFinishEdit( property );
			}
		};

		picker.OnPickerClosed = () =>
		{
			if ( finished ) return;
			finished = true;

			if ( version == Version )
			{
				NextVersion();
				RestorePreview();
			}

			property.Parent?.NoteFinishEdit( property );
		};
	}
}
