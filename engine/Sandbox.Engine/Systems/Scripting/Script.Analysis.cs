namespace Sandbox;

public sealed partial class Script
{
	/// <summary>Immutable editor data for one source, input and permission snapshot.</summary>
	public sealed partial class Analysis
	{
		private readonly Breen.EditorAnalysis snapshot;
		private readonly ScriptReceiverSource receiver;

		/// <summary>The exact source text to which all ranges refer.</summary>
		public string Source => receiver?.Original ?? snapshot.Document.Source;

		/// <summary>Lexical ranges for syntax highlighting, excluding whitespace.</summary>
		public IReadOnlyList<Token> Tokens { get; }

		/// <summary>Editor diagnostics. An empty list does not guarantee successful execution.</summary>
		public IReadOnlyList<Diagnostic> Diagnostics { get; }

		/// <summary>Host input metadata captured by this snapshot, including inputs not used by the source.</summary>
		public IReadOnlyList<Input> Inputs { get; }

		internal Analysis( Breen.EditorAnalysis snapshot, ScriptReceiverSource receiver = null )
		{
			this.snapshot = snapshot;
			this.receiver = receiver;
			Tokens = Array.AsReadOnly( snapshot.Document.Tokens.Select( TokenFrom ).ToArray() );
			Diagnostics = Array.AsReadOnly( snapshot.Diagnostics.Select( error => error.ToEngineDiagnostic() with { Span = OriginalSpan( error.Span ) } ).ToArray() );
			Inputs = Array.AsReadOnly( snapshot.Inputs.Select( input => input.ToEngineInput() with { Name = input.Name == receiver?.InputName ? "this" : input.Name } ).ToArray() );
		}

		private SourceSpan OriginalSpan( Breen.SourceSpan span ) => receiver?.ToOriginal( span.ToEngineSpan() ) ?? span.ToEngineSpan();
		private int CompiledOffset( int position ) => receiver?.ToCompiled( position ) ?? position;

		private Token TokenFrom( Breen.Token token ) => new( OriginalSpan( token.Span ), receiver?.IsReceiver( token.Span.Start ) == true ? TokenKind.Keyword : (TokenKind)token.Kind );

		/// <summary>Returns the token covering a UTF-16 character offset, or null for whitespace or EOF.</summary>
		public Token? GetToken( int position )
		{
			CheckPosition( position );
			return snapshot.Document.GetTokenAt( CompiledOffset( position ) ) is { } token ? TokenFrom( token ) : null;
		}

		/// <summary>Returns symbol information at a UTF-16 character offset without allocating.</summary>
		public Symbol? GetSymbol( int position )
		{
			CheckPosition( position );
			if ( snapshot.GetSymbol( CompiledOffset( position ) ) is not { } symbol ) return null;
			var result = symbol.ToEngineSymbol();
			if ( receiver is null ) return result;
			if ( receiver.IsReceiver( result.Span.Start ) )
				result = result with { Name = "this", Detail = $"{result.Type?.Name} this" };
			return result with { Span = receiver.ToOriginal( result.Span ), Declaration = result.Declaration is { } location ? receiver.ToOriginal( location ) : null };
		}

		/// <summary>
		/// Returns permitted suggestions at a UTF-16 caret offset. Accept a suggestion by replacing
		/// ReplacementSpan with its InsertText in this snapshot's source. Queries do not execute host code.
		/// </summary>
		public CompletionList GetCompletions( int position )
		{
			CheckPosition( position );
			var result = snapshot.GetCompletions( CompiledOffset( position ) ).ToEngineCompletionList();
			if ( receiver is null ) return result;

			var items = result.Items.Select( item => item.Kind == SymbolKind.Input && item.Label == receiver.InputName
				? item with { Label = "this", InsertText = "this", Detail = $"{item.Type?.Name} this" }
				: item );
			return new( receiver.ToOriginal( result.ReplacementSpan ), Array.AsReadOnly( items.ToArray() ) );
		}

		private void CheckPosition( int position ) => ArgumentOutOfRangeException.ThrowIfGreaterThan( (uint)position, (uint)Source.Length, nameof( position ) );
	}
}
