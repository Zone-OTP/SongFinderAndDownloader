"""Identify one audio file with Shazam (shazamio).

Usage: python shazam_recognize.py <audio-file>

Prints one JSON line to stdout:
  {"found": true, "artist": "...", "title": "..."}
  {"found": false}
Errors print {"found": false, "error": "..."} and exit with code 1.
"""
import asyncio
import json
import sys


def _get(obj, key):
    if obj is None:
        return None
    if isinstance(obj, dict):
        return obj.get(key)
    return getattr(obj, key, None)


def _extract(out):
    track = _get(out, "track")
    if track is None:
        return None
    title = _get(track, "title")
    artist = _get(track, "subtitle") or _get(track, "artist")
    if not title and not artist:
        return None
    return {"found": True, "artist": artist or "Unknown Artist", "title": title or "Unknown Title"}


async def _recognize(shazam, path):
    # New shazamio: recognize(). Old shazamio: recognize_song().
    if hasattr(shazam, "recognize_song"):
        return await shazam.recognize_song(path)
    return await shazam.recognize(path)


async def main():
    if len(sys.argv) < 2:
        print(json.dumps({"found": False, "error": "No audio file was given."}))
        return 2

    try:
        from shazamio import Shazam
    except ImportError:
        print(json.dumps({"found": False, "error": "shazamio is not installed. Run: pip install -r requirements.txt"}))
        return 1

    shazam = Shazam()
    try:
        if hasattr(shazam, "__aenter__"):
            async with shazam as client:
                out = await _recognize(client, sys.argv[1])
        else:
            out = await _recognize(shazam, sys.argv[1])
    except Exception as exc:  # network error, bad file, changed API, etc.
        print(json.dumps({"found": False, "error": str(exc)[:500]}))
        return 1

    result = _extract(out)
    print(json.dumps(result if result else {"found": False}))
    return 0


if __name__ == "__main__":
    sys.exit(asyncio.run(main()))
