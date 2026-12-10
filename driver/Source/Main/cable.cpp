/*++

Copyright (c) AudioMixer contributors. Licensed under the MS-PL (see driver/LICENSE).

Module Name:

    cable.cpp

Abstract:

    The in-driver cable from "Mic Feed" to "Microphone" (see cable.h).

    Both streams advance on the same clock (QPC), but their position updates run on separate timers, so in any one
    update the microphone can ask for audio the feed hasn't written yet. The cable therefore keeps a small cushion
    (CUSHION_BYTES) before it starts handing audio over, refills it after an underrun, and drops the oldest audio if
    more than MAX_FILL_BYTES builds up, so latency stays between about 10 and 30 ms.

    Everything moves in whole frames: the cable's write and read positions are kept equal to the feed's and the
    microphone's stream positions modulo the frame size, so a gap or a restart can never shift the channels.

--*/

#include "definitions.h"
#include "cable.h"

#define CABLE_POOLTAG           'bCmA'

// Audio the cable holds before it starts handing it over: 10 ms.
#define CUSHION_BYTES           (480 * CABLE_FRAME_BYTES)
// The most it lets build up before dropping the oldest: 30 ms.
#define MAX_FILL_BYTES          (1440 * CABLE_FRAME_BYTES)

static_assert(CABLE_BUFFER_BYTES % CABLE_FRAME_BYTES == 0, "the buffer holds whole frames");

typedef struct _CABLE
{
    KSPIN_LOCK  Lock;
    BYTE*       Buffer;
    ULONGLONG   Written;        // total bytes the feed has written since it started
    ULONGLONG   Read;           // total bytes taken from the buffer since the feed started
    BOOLEAN     FeedRunning;
    BOOLEAN     Primed;         // the cushion is there: hand audio over
} CABLE;

static CABLE g_Cable;

#pragma code_seg("PAGE")
NTSTATUS CableInitialize()
{
    PAGED_CODE();

    RtlZeroMemory(&g_Cable, sizeof(g_Cable));
    KeInitializeSpinLock(&g_Cable.Lock);
    g_Cable.Buffer = (BYTE*)ExAllocatePool2(POOL_FLAG_NON_PAGED, CABLE_BUFFER_BYTES, CABLE_POOLTAG);
    return g_Cable.Buffer != NULL ? STATUS_SUCCESS : STATUS_INSUFFICIENT_RESOURCES;
}

VOID CableCleanup()
{
    PAGED_CODE();

    if (g_Cable.Buffer != NULL)
    {
        ExFreePoolWithTag(g_Cable.Buffer, CABLE_POOLTAG);
        g_Cable.Buffer = NULL;
    }
}

#pragma code_seg()

// Clears the buffer. Called with the lock held.
static VOID CableClearLocked()
{
    g_Cable.Written = 0;
    g_Cable.Read = 0;
    g_Cable.Primed = FALSE;
}

VOID CableSetFeedRunning(_In_ BOOLEAN Running)
{
    KIRQL irql;
    KeAcquireSpinLock(&g_Cable.Lock, &irql);
    g_Cable.FeedRunning = Running;
    CableClearLocked();
    KeReleaseSpinLock(&g_Cable.Lock, irql);
}

VOID CableWrite(_In_reads_bytes_(Length) const BYTE* Data, _In_ ULONG Length, _In_ ULONGLONG StreamPosition)
{
    KIRQL irql;
    KeAcquireSpinLock(&g_Cable.Lock, &irql);

    if (g_Cable.Buffer != NULL && g_Cable.FeedRunning)
    {
        // Keep each byte at the same place within a frame as in the feed's stream (write position equal to the stream
        // position modulo the frame size). After a restart from pause the stream can be mid-frame: drop the bytes up
        // to the next frame boundary without storing them.
        ULONG skip = (ULONG)((g_Cable.Written - StreamPosition) % CABLE_FRAME_BYTES);
        skip = min(skip, Length);
        Data += skip;
        Length -= skip;

        // More than the buffer holds can only mean the reader stopped: keep the newest.
        if (Length > CABLE_BUFFER_BYTES)
        {
            Data += Length - CABLE_BUFFER_BYTES;
            g_Cable.Written += Length - CABLE_BUFFER_BYTES;
            Length = CABLE_BUFFER_BYTES;
        }

        while (Length > 0)
        {
            ULONG offset = (ULONG)(g_Cable.Written % CABLE_BUFFER_BYTES);
            ULONG run = min(Length, CABLE_BUFFER_BYTES - offset);
            RtlCopyMemory(g_Cable.Buffer + offset, Data, run);
            g_Cable.Written += run;
            Data += run;
            Length -= run;
        }

        // Overwrote audio that was never read: move the read position past it, in whole frames.
        if (g_Cable.Written - g_Cable.Read > CABLE_BUFFER_BYTES)
        {
            ULONGLONG lost = g_Cable.Written - g_Cable.Read - CABLE_BUFFER_BYTES;
            g_Cable.Read += (lost + CABLE_FRAME_BYTES - 1) / CABLE_FRAME_BYTES * CABLE_FRAME_BYTES;
        }
    }

    KeReleaseSpinLock(&g_Cable.Lock, irql);
}

VOID CableRead(_Out_writes_bytes_(Length) BYTE* Data, _In_ ULONG Length, _In_ ULONGLONG StreamPosition)
{
    KIRQL irql;
    KeAcquireSpinLock(&g_Cable.Lock, &irql);

    ULONG copied = 0;

    if (g_Cable.Buffer != NULL && g_Cable.FeedRunning)
    {
        // Keep the read position in step with the microphone's position, frame-wise, so the next byte read lands on the
        // same byte of a frame in the microphone's stream.
        ULONG skew = (ULONG)((StreamPosition - g_Cable.Read) % CABLE_FRAME_BYTES);

        ULONGLONG available = g_Cable.Written - g_Cable.Read;

        if (!g_Cable.Primed && available >= CUSHION_BYTES + Length + skew)
        {
            g_Cable.Primed = TRUE;
        }

        if (g_Cable.Primed)
        {
            g_Cable.Read += skew;
            available -= skew;

            // Too much built up (the feed started long before the mic was read): drop the oldest, whole frames.
            if (available > MAX_FILL_BYTES + Length)
            {
                ULONGLONG drop = (available - CUSHION_BYTES - Length) / CABLE_FRAME_BYTES * CABLE_FRAME_BYTES;
                g_Cable.Read += drop;
                available -= drop;
            }

            if (available >= Length)
            {
                ULONG remaining = Length;
                while (remaining > 0)
                {
                    ULONG offset = (ULONG)(g_Cable.Read % CABLE_BUFFER_BYTES);
                    ULONG run = min(remaining, CABLE_BUFFER_BYTES - offset);
                    RtlCopyMemory(Data + copied, g_Cable.Buffer + offset, run);
                    g_Cable.Read += run;
                    copied += run;
                    remaining -= run;
                }
            }
            else
            {
                // Underrun: silence this time, and wait for the cushion again.
                g_Cable.Primed = FALSE;
            }
        }
    }

    if (copied < Length)
    {
        RtlZeroMemory(Data + copied, Length - copied);
    }

    KeReleaseSpinLock(&g_Cable.Lock, irql);
}
