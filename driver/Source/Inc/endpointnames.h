/*++

Copyright (c) AudioMixer contributors. Licensed under the MS-PL (see driver/LICENSE).

Module Name:

    endpointnames.h

Abstract:

    Name GUIDs of AudioMixer's endpoints. Each is set as the Name of an endpoint's topology bridge pin; the INF maps it
    to the name Windows shows (HKLM\SYSTEM\CurrentControlSet\Control\MediaCategories\{GUID}\Name). Keep these in step
    with the INF's [Strings].

--*/

#ifndef _AUDIOMIXER_ENDPOINTNAMES_H_
#define _AUDIOMIXER_ENDPOINTNAMES_H_

// {34fa782b-dc2d-42cc-a8ba-e39bf390ea8d}
static const GUID AM_NAME_GAME    = { 0x34fa782b, 0xdc2d, 0x42cc, { 0xa8, 0xba, 0xe3, 0x9b, 0xf3, 0x90, 0xea, 0x8d } };
// {2c90590c-eefb-4698-86ac-fb7171b8347a}
static const GUID AM_NAME_CHAT    = { 0x2c90590c, 0xeefb, 0x4698, { 0x86, 0xac, 0xfb, 0x71, 0x71, 0xb8, 0x34, 0x7a } };
// {d31b85c5-e819-4f5f-ba99-ba8cf0e60b8d}
static const GUID AM_NAME_MEDIA   = { 0xd31b85c5, 0xe819, 0x4f5f, { 0xba, 0x99, 0xba, 0x8c, 0xf0, 0xe6, 0x0b, 0x8d } };
// {5f43dc9c-4e4c-44c8-b012-a27b6ef04e7b}
static const GUID AM_NAME_AUX     = { 0x5f43dc9c, 0x4e4c, 0x44c8, { 0xb0, 0x12, 0xa2, 0x7b, 0x6e, 0xf0, 0x4e, 0x7b } };
// {d2cbc2d6-3356-43bf-b24e-5785138d2b47}
static const GUID AM_NAME_MICFEED = { 0xd2cbc2d6, 0x3356, 0x43bf, { 0xb2, 0x4e, 0x57, 0x85, 0x13, 0x8d, 0x2b, 0x47 } };
// {2b90d226-794b-4e4d-a761-b9ec6a1c82ed}
static const GUID AM_NAME_MIC     = { 0x2b90d226, 0x794b, 0x4e4d, { 0xa7, 0x61, 0xb9, 0xec, 0x6a, 0x1c, 0x82, 0xed } };

#endif // _AUDIOMIXER_ENDPOINTNAMES_H_
