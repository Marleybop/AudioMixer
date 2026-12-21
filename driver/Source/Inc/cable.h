/*++

Copyright (c) AudioMixer contributors. Licensed under the MS-PL (see driver/LICENSE).

Module Name:

    cable.h

Abstract:

    The in-driver cable from the "Mic Feed" playback endpoint to the "Microphone" recording endpoint. AudioMixer plays
    the processed mic into the feed; the feed's stream writes what it plays into the cable, and the microphone's stream
    reads it back out. Both endpoints use the same format (48 kHz stereo 32-bit), so bytes cross unchanged.

    The write and read functions are called while updating stream positions, at up to DISPATCH_LEVEL.

--*/

#ifndef _AUDIOMIXER_CABLE_H_
#define _AUDIOMIXER_CABLE_H_

// Bytes per frame of the shared format (2 channels x 4 bytes).
#define CABLE_FRAME_BYTES       8
// One second at 48 kHz.
#define CABLE_BUFFER_BYTES      (48000 * CABLE_FRAME_BYTES)

// Allocates the cable. PASSIVE_LEVEL, once, before any stream is created.
NTSTATUS CableInitialize();

// Frees the cable. PASSIVE_LEVEL, once, after every stream is gone.
VOID CableCleanup();

// The feed started (TRUE) or stopped (FALSE). Stopping clears what's buffered, so the mic goes silent at once.
VOID CableSetFeedRunning(_In_ BOOLEAN Running);

// The feed played Length bytes, starting at byte StreamPosition of its stream.
VOID CableWrite(_In_reads_bytes_(Length) const BYTE* Data, _In_ ULONG Length, _In_ ULONGLONG StreamPosition);

// The microphone needs Length bytes, starting at byte StreamPosition of its stream. Fills them from the cable, with
// silence for anything it doesn't have.
VOID CableRead(_Out_writes_bytes_(Length) BYTE* Data, _In_ ULONG Length, _In_ ULONGLONG StreamPosition);

#endif // _AUDIOMIXER_CABLE_H_
