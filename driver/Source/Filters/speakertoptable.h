/*++

Copyright (c) Microsoft Corporation All Rights Reserved
Modified for AudioMixer.

Module Name:

    speakertoptable.h

Abstract:

    Topology tables for AudioMixer's playback endpoints (Game, Chat, Media, Aux and the mic feed).

    Unlike Microsoft's sample there are no volume or mute nodes: without them Windows applies an endpoint's volume and
    mute itself, in the audio engine, before the loopback tap AudioMixer records from. With hardware nodes the volume
    would be handed to this driver, which discards the audio, and the volume keys would do nothing.

--*/

#ifndef _SIMPLEAUDIOSAMPLE_SPEAKERTOPTABLE_H_
#define _SIMPLEAUDIOSAMPLE_SPEAKERTOPTABLE_H_

#include "endpointnames.h"

//=============================================================================
static
KSDATARANGE SpeakerTopoPinDataRangesBridge[] =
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

//=============================================================================
static
PKSDATARANGE SpeakerTopoPinDataRangePointersBridge[] =
{
  &SpeakerTopoPinDataRangesBridge[0]
};

//=============================================================================
// The pins of one playback endpoint's topology filter. The line-out pin's Name GUID is what gives the endpoint its
// name in Windows (the INF maps each GUID to a name under MediaCategories). The category is line-out, not speaker:
// Windows always names speaker-category endpoints "Speakers" and ignores the pin name for them.
#define AM_RENDER_TOPO_PINS(Pins, NameGuid)                                         \
static                                                                              \
PCPIN_DESCRIPTOR Pins[] =                                                           \
{                                                                                   \
  /* KSPIN_TOPO_WAVEOUT_SOURCE */                                                   \
  {                                                                                 \
    0, 0, 0, NULL,                                                                  \
    {                                                                               \
      0, NULL, 0, NULL,                                                             \
      SIZEOF_ARRAY(SpeakerTopoPinDataRangePointersBridge),                          \
      SpeakerTopoPinDataRangePointersBridge,                                        \
      KSPIN_DATAFLOW_IN,                                                            \
      KSPIN_COMMUNICATION_NONE,                                                     \
      &KSCATEGORY_AUDIO,                                                            \
      NULL,                                                                         \
      0                                                                             \
    }                                                                               \
  },                                                                                \
  /* KSPIN_TOPO_LINEOUT_DEST */                                                     \
  {                                                                                 \
    0, 0, 0, NULL,                                                                  \
    {                                                                               \
      0, NULL, 0, NULL,                                                             \
      SIZEOF_ARRAY(SpeakerTopoPinDataRangePointersBridge),                          \
      SpeakerTopoPinDataRangePointersBridge,                                        \
      KSPIN_DATAFLOW_OUT,                                                           \
      KSPIN_COMMUNICATION_NONE,                                                     \
      &KSNODETYPE_LINE_CONNECTOR,                                                   \
      &NameGuid,                                                                    \
      0                                                                             \
    }                                                                               \
  }                                                                                 \
};

//=============================================================================
// 7.1: AudioMixer renders surround channels itself (spatial audio), so the channel endpoints carry all eight.
static
KSJACK_DESCRIPTION SpeakerJackDescBridge =
{
    KSAUDIO_SPEAKER_7POINT1_SURROUND,
    JACKDESC_RGB(0xB3,0xC9,0x8C),              // Color spec for green
    eConnTypeUnknown,
    eGeoLocFront,
    eGenLocPrimaryBox,
    ePortConnIntegratedDevice,
    TRUE
};

// Only return a KSJACK_DESCRIPTION for the physical bridge pin.
static
PKSJACK_DESCRIPTION SpeakerJackDescriptions[] =
{
    NULL,
    &SpeakerJackDescBridge
};

//=============================================================================
// Straight through: no volume, no mute (see the top of this file).
static
PCCONNECTION_DESCRIPTOR SpeakerTopoMiniportConnections[] =
{
    //  FromNode,                 FromPin,                      ToNode,                 ToPin
    {   PCFILTER_NODE,            KSPIN_TOPO_WAVEOUT_SOURCE,    PCFILTER_NODE,          KSPIN_TOPO_LINEOUT_DEST }
};

//=============================================================================
static
PCPROPERTY_ITEM PropertiesSpeakerTopoFilter[] =
{
    {
        &KSPROPSETID_Jack,
        KSPROPERTY_JACK_DESCRIPTION,
        KSPROPERTY_TYPE_GET |
        KSPROPERTY_TYPE_BASICSUPPORT,
        PropertyHandler_SpeakerTopoFilter
    },
    {
        &KSPROPSETID_Jack,
        KSPROPERTY_JACK_DESCRIPTION2,
        KSPROPERTY_TYPE_GET |
        KSPROPERTY_TYPE_BASICSUPPORT,
        PropertyHandler_SpeakerTopoFilter
    }
};

DEFINE_PCAUTOMATION_TABLE_PROP(AutomationSpeakerTopoFilter, PropertiesSpeakerTopoFilter);

//=============================================================================
#define AM_RENDER_TOPO_FILTER(Filter, Pins)                                         \
static                                                                              \
PCFILTER_DESCRIPTOR Filter =                                                        \
{                                                                                   \
  0,                                            /* Version */                       \
  &AutomationSpeakerTopoFilter,                 /* AutomationTable */               \
  sizeof(PCPIN_DESCRIPTOR),                     /* PinSize */                       \
  SIZEOF_ARRAY(Pins),                           /* PinCount */                      \
  Pins,                                         /* Pins */                          \
  sizeof(PCNODE_DESCRIPTOR),                    /* NodeSize */                      \
  0,                                            /* NodeCount */                     \
  NULL,                                         /* Nodes */                         \
  SIZEOF_ARRAY(SpeakerTopoMiniportConnections), /* ConnectionCount */               \
  SpeakerTopoMiniportConnections,               /* Connections */                   \
  0,                                            /* CategoryCount */                 \
  NULL                                          /* Categories */                    \
};

AM_RENDER_TOPO_PINS(GameTopoPins, AM_NAME_GAME)
AM_RENDER_TOPO_PINS(ChatTopoPins, AM_NAME_CHAT)
AM_RENDER_TOPO_PINS(MediaTopoPins, AM_NAME_MEDIA)
AM_RENDER_TOPO_PINS(AuxTopoPins, AM_NAME_AUX)
AM_RENDER_TOPO_PINS(MicFeedTopoPins, AM_NAME_MICFEED)

AM_RENDER_TOPO_FILTER(GameTopoFilterDescriptor, GameTopoPins)
AM_RENDER_TOPO_FILTER(ChatTopoFilterDescriptor, ChatTopoPins)
AM_RENDER_TOPO_FILTER(MediaTopoFilterDescriptor, MediaTopoPins)
AM_RENDER_TOPO_FILTER(AuxTopoFilterDescriptor, AuxTopoPins)
AM_RENDER_TOPO_FILTER(MicFeedTopoFilterDescriptor, MicFeedTopoPins)

#endif // _SIMPLEAUDIOSAMPLE_SPEAKERTOPTABLE_H_
