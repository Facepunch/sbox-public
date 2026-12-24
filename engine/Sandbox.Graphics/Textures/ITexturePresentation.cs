namespace Sandbox;

/// <summary>A texture owner whose playback follows whether UI presents its pixels.</summary>
internal interface ITexturePresentation
{
	void TrackPresentation( bool presented );
}
