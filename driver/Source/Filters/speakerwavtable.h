/*++

Copyright (c) Microsoft Corporation All Rights Reserved
Modified for AudioMixer.

Module Name:

    speakerwavtable.h

Abstract:

    Wave tables for AudioMixer's playback endpoints.

    - Game, Chat, Media and Aux: 48 kHz, 7.1 or stereo, 16 or 32 bit. 7.1 is the default so games output surround
      for AudioMixer's spatial audio. Only 48 kHz, so nothing is resampled before AudioMixer's engine.
    - Mic feed: exactly the microphone's format (48 kHz stereo 32-bit), so the driver copies bytes from one to the
      other without converting.

--*/

#ifndef _SIMPLEAUDIOSAMPLE_SPEAKERWAVTABLE_H_
#define _SIMPLEAUDIOSAMPLE_SPEAKERWAVTABLE_H_

#define SPEAKER_DEVICE_MAX_CHANNELS                 8       // Max Channels.
#define SPEAKER_HOST_MAX_CHANNELS                   8       // Max Channels.
#define SPEAKER_HOST_MIN_BITS_PER_SAMPLE            16      // Min Bits Per Sample
#define SPEAKER_HOST_MAX_BITS_PER_SAMPLE            32      // Max Bits Per Sample
#define SPEAKER_HOST_MIN_SAMPLE_RATE                48000   // Min Sample Rate
#define SPEAKER_HOST_MAX_SAMPLE_RATE                48000   // Max Sample Rate

#define MICFEED_DEVICE_MAX_CHANNELS                 2
#define MICFEED_BITS_PER_SAMPLE                     32
#define MICFEED_SAMPLE_RATE                         48000

//
// Max # of pin instances.
//
#define SPEAKER_MAX_INPUT_SYSTEM_STREAMS            1

// One PCM format entry: channels, bits per sample (container and valid), speaker mask.
#define AM_PCM_FORMAT(Channels, Bits, Mask)                                         \
    {                                                                               \
        {                                                                           \
            sizeof(KSDATAFORMAT_WAVEFORMATEXTENSIBLE),                              \
            0,                                                                      \
            0,                                                                      \
            0,                                                                      \
            STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),                                  \
            STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM),                                 \
            STATICGUIDOF(KSDATAFORMAT_SPECIFIER_WAVEFORMATEX)                       \
        },                                                                          \
        {                                                                           \
            {                                                                       \
                WAVE_FORMAT_EXTENSIBLE,                                             \
                (Channels),                                                         \
                48000,                                                              \
                48000 * (Channels) * (Bits) / 8,                                    \
                (Channels) * (Bits) / 8,                                            \
                (Bits),                                                             \
                sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX)                 \
            },                                                                      \
            (Bits),                                                                 \
            (Mask),                                                                 \
            STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM)                                  \
        }                                                                           \
    }

//=============================================================================
// Channel endpoints (Game, Chat, Media, Aux)
//=============================================================================
static
KSDATAFORMAT_WAVEFORMATEXTENSIBLE SpeakerHostPinSupportedDeviceFormats[] =
{
    AM_PCM_FORMAT(8, 16, KSAUDIO_SPEAKER_7POINT1_SURROUND),    // 0: default
    AM_PCM_FORMAT(8, 32, KSAUDIO_SPEAKER_7POINT1_SURROUND),    // 1
    AM_PCM_FORMAT(2, 16, KSAUDIO_SPEAKER_STEREO),              // 2
    AM_PCM_FORMAT(2, 32, KSAUDIO_SPEAKER_STEREO),              // 3
};

//
// Supported modes (only on streaming pins).
//
static
MODE_AND_DEFAULT_FORMAT SpeakerHostPinSupportedDeviceModes[] =
{
    {
        STATIC_AUDIO_SIGNALPROCESSINGMODE_DEFAULT,
        &SpeakerHostPinSupportedDeviceFormats[0].DataFormat  // 48 kHz 7.1
    }
};

//
// The entries here must follow the same order as the filter's pin
// descriptor array.
//
static
PIN_DEVICE_FORMATS_AND_MODES SpeakerPinDeviceFormatsAndModes[] =
{
    {
        SystemRenderPin,
        SpeakerHostPinSupportedDeviceFormats,
        SIZEOF_ARRAY(SpeakerHostPinSupportedDeviceFormats),
        SpeakerHostPinSupportedDeviceModes,
        SIZEOF_ARRAY(SpeakerHostPinSupportedDeviceModes)
    },
    {
        BridgePin,
        NULL,
        0,
        NULL,
        0
    }
};

//=============================================================================
static
KSDATARANGE_AUDIO SpeakerPinDataRangesStream[] =
{
    { // 0
        {
            sizeof(KSDATARANGE_AUDIO),
            KSDATARANGE_ATTRIBUTES,         // An attributes list follows this data range
            0,
            0,
            STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),
            STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM),
            STATICGUIDOF(KSDATAFORMAT_SPECIFIER_WAVEFORMATEX)
        },
        SPEAKER_HOST_MAX_CHANNELS,
        SPEAKER_HOST_MIN_BITS_PER_SAMPLE,
        SPEAKER_HOST_MAX_BITS_PER_SAMPLE,
        SPEAKER_HOST_MIN_SAMPLE_RATE,
        SPEAKER_HOST_MAX_SAMPLE_RATE
    }
};

static
PKSDATARANGE SpeakerPinDataRangePointersStream[] =
{
    PKSDATARANGE(&SpeakerPinDataRangesStream[0]),
    PKSDATARANGE(&PinDataRangeAttributeList),
};

//=============================================================================
// Mic feed
//=============================================================================
static
KSDATAFORMAT_WAVEFORMATEXTENSIBLE MicFeedHostPinSupportedDeviceFormats[] =
{
    AM_PCM_FORMAT(MICFEED_DEVICE_MAX_CHANNELS, MICFEED_BITS_PER_SAMPLE, KSAUDIO_SPEAKER_STEREO),
};

static
MODE_AND_DEFAULT_FORMAT MicFeedHostPinSupportedDeviceModes[] =
{
    {
        STATIC_AUDIO_SIGNALPROCESSINGMODE_DEFAULT,
        &MicFeedHostPinSupportedDeviceFormats[0].DataFormat
    }
};

static
PIN_DEVICE_FORMATS_AND_MODES MicFeedPinDeviceFormatsAndModes[] =
{
    {
        SystemRenderPin,
        MicFeedHostPinSupportedDeviceFormats,
        SIZEOF_ARRAY(MicFeedHostPinSupportedDeviceFormats),
        MicFeedHostPinSupportedDeviceModes,
        SIZEOF_ARRAY(MicFeedHostPinSupportedDeviceModes)
    },
    {
        BridgePin,
        NULL,
        0,
        NULL,
        0
    }
};

static
KSDATARANGE_AUDIO MicFeedPinDataRangesStream[] =
{
    {
        {
            sizeof(KSDATARANGE_AUDIO),
            KSDATARANGE_ATTRIBUTES,
            0,
            0,
            STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),
            STATICGUIDOF(KSDATAFORMAT_SUBTYPE_PCM),
            STATICGUIDOF(KSDATAFORMAT_SPECIFIER_WAVEFORMATEX)
        },
        MICFEED_DEVICE_MAX_CHANNELS,
        MICFEED_BITS_PER_SAMPLE,
        MICFEED_BITS_PER_SAMPLE,
        MICFEED_SAMPLE_RATE,
        MICFEED_SAMPLE_RATE
    }
};

static
PKSDATARANGE MicFeedPinDataRangePointersStream[] =
{
    PKSDATARANGE(&MicFeedPinDataRangesStream[0]),
    PKSDATARANGE(&PinDataRangeAttributeList),
};

//=============================================================================
static
KSDATARANGE SpeakerPinDataRangesBridge[] =
{
    {
        sizeof(KSDATARANGE),
        0,
        0,
        0,
        STATICGUIDOF(KSDATAFORMAT_TYPE_AUDIO),
        STATICGUIDOF(KSDATAFORMAT_SUBTYPE_ANALOG),
        STATICGUIDOF(KSDATAFORMAT_SPECIFIER_NONE)
    }
};

static
PKSDATARANGE SpeakerPinDataRangePointersBridge[] =
{
    &SpeakerPinDataRangesBridge[0]
};

//=============================================================================
// The two pins of a playback wave filter: the streaming pin the audio engine writes to, and the bridge to topology.
#define AM_RENDER_WAVE_PINS(Pins, StreamRanges)                                     \
static                                                                              \
PCPIN_DESCRIPTOR Pins[] =                                                           \
{                                                                                   \
    /* Wave Out Streaming Pin (Renderer) KSPIN_WAVE_RENDER3_SINK_SYSTEM */          \
    {                                                                               \
        SPEAKER_MAX_INPUT_SYSTEM_STREAMS,                                           \
        SPEAKER_MAX_INPUT_SYSTEM_STREAMS,                                           \
        0,                                                                          \
        NULL,                                                                       \
        {                                                                           \
            0, NULL, 0, NULL,                                                       \
            SIZEOF_ARRAY(StreamRanges),                                             \
            StreamRanges,                                                           \
            KSPIN_DATAFLOW_IN,                                                      \
            KSPIN_COMMUNICATION_SINK,                                               \
            &KSCATEGORY_AUDIO,                                                      \
            NULL,                                                                   \
            0                                                                       \
        }                                                                           \
    },                                                                              \
    /* Wave Out Bridge Pin (Renderer) KSPIN_WAVE_RENDER3_SOURCE */                  \
    {                                                                               \
        0, 0, 0, NULL,                                                              \
        {                                                                           \
            0, NULL, 0, NULL,                                                       \
            SIZEOF_ARRAY(SpeakerPinDataRangePointersBridge),                        \
            SpeakerPinDataRangePointersBridge,                                      \
            KSPIN_DATAFLOW_OUT,                                                     \
            KSPIN_COMMUNICATION_NONE,                                               \
            &KSCATEGORY_AUDIO,                                                      \
            NULL,                                                                   \
            0                                                                       \
        }                                                                           \
    },                                                                              \
};

AM_RENDER_WAVE_PINS(SpeakerWaveMiniportPins, SpeakerPinDataRangePointersStream)
AM_RENDER_WAVE_PINS(MicFeedWaveMiniportPins, MicFeedPinDataRangePointersStream)

//=============================================================================
//
//                   ----------------------------
//                   |                          |
//  Host Pin     0-->|                          |--> 1 KSPIN_WAVE_RENDER3_SOURCE
//                   |                          |
//                   ----------------------------
static
PCCONNECTION_DESCRIPTOR SpeakerWaveMiniportConnections[] =
{
    { PCFILTER_NODE,            KSPIN_WAVE_RENDER3_SINK_SYSTEM,     PCFILTER_NODE,   KSPIN_WAVE_RENDER3_SOURCE }
};

//=============================================================================
static
PCPROPERTY_ITEM PropertiesSpeakerWaveFilter[] =
{
    {
        &KSPROPSETID_Pin,
        KSPROPERTY_PIN_PROPOSEDATAFORMAT,
        KSPROPERTY_TYPE_SET | KSPROPERTY_TYPE_BASICSUPPORT,
        PropertyHandler_WaveFilter
    },
    {
        &KSPROPSETID_Pin,
        KSPROPERTY_PIN_PROPOSEDATAFORMAT2,
        KSPROPERTY_TYPE_GET | KSPROPERTY_TYPE_BASICSUPPORT,
        PropertyHandler_WaveFilter
    }
};

DEFINE_PCAUTOMATION_TABLE_PROP(AutomationSpeakerWaveFilter, PropertiesSpeakerWaveFilter);

//=============================================================================
#define AM_RENDER_WAVE_FILTER(Filter, Pins)                                         \
static                                                                              \
PCFILTER_DESCRIPTOR Filter =                                                        \
{                                                                                   \
    0,                                              /* Version */                   \
    &AutomationSpeakerWaveFilter,                   /* AutomationTable */           \
    sizeof(PCPIN_DESCRIPTOR),                       /* PinSize */                   \
    SIZEOF_ARRAY(Pins),                             /* PinCount */                  \
    Pins,                                           /* Pins */                      \
    sizeof(PCNODE_DESCRIPTOR),                      /* NodeSize */                  \
    0,                                              /* NodeCount */                 \
    NULL,                                           /* Nodes */                     \
    SIZEOF_ARRAY(SpeakerWaveMiniportConnections),   /* ConnectionCount */           \
    SpeakerWaveMiniportConnections,                 /* Connections */               \
    0,                                              /* CategoryCount */             \
    NULL                                            /* Categories: defaults */      \
};

AM_RENDER_WAVE_FILTER(SpeakerWaveMiniportFilterDescriptor, SpeakerWaveMiniportPins)
AM_RENDER_WAVE_FILTER(MicFeedWaveMiniportFilterDescriptor, MicFeedWaveMiniportPins)

#endif // _SIMPLEAUDIOSAMPLE_SPEAKERWAVTABLE_H_
