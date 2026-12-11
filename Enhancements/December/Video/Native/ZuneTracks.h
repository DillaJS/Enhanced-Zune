#ifndef ZUNE_TRACKS_H
#define ZUNE_TRACKS_H
#include <windows.h>
#include <stdint.h>
#include <stddef.h>
#include <mpv/client.h>
#define ZMP_TRACK_MAX 128
#define ZMP_TRACK_REPLY (1ull<<63)
#pragma pack(push,8)
typedef struct ZuneMpvTrackV1 {int64_t id;uint32_t type,flags,channels,sampleRate;wchar_t title[128],language[32],codec[32];} ZuneMpvTrackV1;
typedef struct ZuneMpvTracksV1 {uint32_t cbSize,version;uint64_t generation;uint32_t count,flags;int64_t audioId,subtitleId;int32_t error;uint32_t reserved;ZuneMpvTrackV1 tracks[ZMP_TRACK_MAX];} ZuneMpvTracksV1;
#pragma pack(pop)
_Static_assert(sizeof(ZuneMpvTrackV1)==408,"track entry ABI");
_Static_assert(offsetof(ZuneMpvTracksV1,tracks)==48,"track header ABI");
_Static_assert(sizeof(ZuneMpvTracksV1)==52272,"track snapshot ABI");
enum {ZMP_AUDIO=1,ZMP_SUBTITLE=2};
enum {ZMP_TRACK_SELECTED=1,ZMP_TRACK_DEFAULT=2,ZMP_TRACK_EXTERNAL=4,ZMP_TRACK_FORCED=8,ZMP_TRACK_HEARING=16,ZMP_TRACK_VISUAL=32};
enum {ZMP_TRACKS_AVAILABLE=1,ZMP_TRACKS_TRUNCATED=2,ZMP_TRACKS_PENDING=4};
/* Requires serialized owner calls. Reads only current real mpv audio/sub tracks. */
int ZmpReadTracks(mpv_handle* core,ZuneMpvTracksV1* out);
/* Returns1 iff the requested positiveID currently exists in the requested type;
 subtitle0 is valid Off. No file load, selection or timing state is changed. */
int ZmpValidTrack(mpv_handle* core,uint32_t type,int64_t id);
int ZmpQueueTrack(mpv_handle* core,uint32_t type,int64_t id,uint64_t request);
int ZmpQueueSubtitleFile(mpv_handle* core,const char* localPath,uint64_t request);
#endif