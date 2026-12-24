using System;

namespace Sandbox.ModelDoc.Document;

/// <summary>A snapshot-backed edit scope. Commit records one undo action; disposing an uncommitted scope restores its starting state.</summary>
public sealed class ModelDocEditTransaction : IDisposable
{
	private readonly ModelDocDocument _document;
	private bool _completed;

	internal ModelDocEditTransaction( ModelDocDocument document, string description )
	{
		_document = document;
		Description = description;
	}

	public string Description { get; }

	public void Commit()
	{
		if ( _completed )
			throw new InvalidOperationException( "This ModelDoc edit transaction has already completed." );

		_document.CompleteTransaction( this, commit: true );
		_completed = true;
	}

	public void Dispose()
	{
		if ( _completed )
			return;

		_document.CompleteTransaction( this, commit: false );
		_completed = true;
	}
}
