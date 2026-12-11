#ifndef ZUNE_MPV_BACKEND_H
#define ZUNE_MPV_BACKEND_H
#include <windows.h>
#include <stdint.h>
#include "ZuneTracks.h"
#include "ZuneChapters.h"
#ifdef ZUNE_MPV_IMPLEMENTATION
#define ZUNEMPV_API __declspec(dllexport)
#else
#define ZUNEMPV_API __declspec(dllimport)
#endif
#ifdef __cplusplus
extern "C" {
#endif
#pragma pack(push,8)
typedef struct ZuneMpvSnapshot {
 uint32_t cbSize,version;
 uint64_t generation;
 int64_t position,duration;
 uint32_t state,canSeek,width,height;
 int32_t error,volume,muted;
 uint32_t reserved;
} ZuneMpvSnapshot;
#pragma pack(pop)
/* Public calls are serialized on the ONE adapter worker that calls Create.
   Create can return failure WITH a nonzero handle after partial connection:
   the caller must retain/Close/poll/retire that handle, never overwrite it.
   The cookie belongs to the isolated host's original-presenter VideoStream.
   This library never disposes an Iris stream or calls Iris managed objects. */
ZUNEMPV_API HRESULT WINAPI ZuneMpv_Create(int32_t cookie,uintptr_t* handle);
ZUNEMPV_API HRESULT WINAPI ZuneMpv_Open(uintptr_t handle,const wchar_t* path,int64_t start100ns,int32_t volume,int32_t muted);
enum ZuneMpvOperation {ZMP_PLAY=1,ZMP_PAUSE=2,ZMP_STOP=3,ZMP_SEEK_ABSOLUTE=4,ZMP_VOLUME=5,ZMP_MUTE=6,ZMP_SELECT_AUDIO=7,ZMP_SELECT_SUBTITLE=8};
/* Snapshot reserved bits; layout remains exactly64 bytes, pack8. */
enum ZuneMpvSnapshotFlags {ZMP_DETACH_REQUEST=1u,ZMP_RETIREMENT_RETRY_PENDING=2u,ZMP_RENDER_WORKER_ALIVE=4u};
ZUNEMPV_API HRESULT WINAPI ZuneMpv_Command(uintptr_t handle,uint32_t operation,int64_t value);
ZUNEMPV_API HRESULT WINAPI ZuneMpv_GetSnapshot(uintptr_t handle,ZuneMpvSnapshot* snapshot);
/* Fixed version1 track snapshot, 52272 bytes, separate from unchanged64B playback snapshot. */
ZUNEMPV_API HRESULT WINAPI ZuneMpv_GetTracks(uintptr_t handle,ZuneMpvTracksV1* snapshot);
ZUNEMPV_API HRESULT WINAPI ZuneMpv_LoadSubtitle(uintptr_t handle,const wchar_t* localPath);
/* Additive version1 chapter API. Existing playback/track layouts are unchanged. */
ZUNEMPV_API HRESULT WINAPI ZuneMpv_GetChapters(uintptr_t handle,ZuneMpvChaptersV1* snapshot);
ZUNEMPV_API HRESULT WINAPI ZuneMpv_SeekChapter(uintptr_t handle,int64_t chapterIndex);
/* Additive preference API; old snapshots, commands and title limits unchanged.
   Apply on the same owner worker BEFORE Open for language/sidecar choices.
   During playback only plain-text font size is updated, preserving authored ASS.
   Empty language strings retain libmpv's file-default auto-selection. */
#pragma pack(push,8)
typedef struct ZuneMpvVideoPreferencesV1 {
 uint32_t cbSize,version,subtitleSize,autoLoadMatching;
 char audioLanguages[128],subtitleLanguages[128];
} ZuneMpvVideoPreferencesV1;
#pragma pack(pop)
ZUNEMPV_API HRESULT WINAPI ZuneMpv_ApplyVideoPreferences(uintptr_t handle,const ZuneMpvVideoPreferencesV1* preferences);
/* Current core only. Managed owner checks epoch; every new core starts at zero. */
ZUNEMPV_API HRESULT WINAPI ZuneMpv_SetSubtitleDelay(uintptr_t handle,double seconds);
/* Current loaded core and owner thread only. A null request reads the property. */
ZUNEMPV_API HRESULT WINAPI ZuneMpv_VideoAdjustment(uintptr_t handle,uint32_t control,const double* request,double* actual);
/* Nonblocking: request render-context retirement/native stop. Snapshot bit0
   requests UI restore/unbind/dispose of ONLY the caller-owned per-video stream.
   A late native detach remains retryable on the SAME render MTA: each native
   wait is at most1000ms plus250ms event/backoff; public calls never perform it.
   The worker remains alive while retrying; Close can wake its backoff. State6
   is published only after native retirement, core termination and thread exit.
   Hard native/GPU errors retain resources rather than falsely report closed. */
ZUNEMPV_API HRESULT WINAPI ZuneMpv_Close(uintptr_t handle);
/* Only after state6 and the worker thread has exited; stale IDs are rejected. */
ZUNEMPV_API HRESULT WINAPI ZuneMpv_Destroy(uintptr_t handle);
#ifdef __cplusplus
}
#endif
#endif
