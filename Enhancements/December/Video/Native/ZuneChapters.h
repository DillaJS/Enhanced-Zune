#ifndef ZUNE_CHAPTERS_H
#define ZUNE_CHAPTERS_H
#include <windows.h>
#include <stdint.h>
#include <stddef.h>
#include <mpv/client.h>
#define ZMP_CHAPTER_MAX 1024
#define ZMP_CHAPTER_TITLE 256
#pragma pack(push,8)
typedef struct ZuneMpvChapterV1 {int32_t index;uint32_t flags;double startSeconds;wchar_t title[ZMP_CHAPTER_TITLE];} ZuneMpvChapterV1;
typedef struct ZuneMpvChaptersV1 {uint32_t cbSize,version;uint64_t generation;uint32_t count,flags;int32_t currentChapter,error;int64_t position100ns,duration100ns;ZuneMpvChapterV1 chapters[ZMP_CHAPTER_MAX];} ZuneMpvChaptersV1;
#pragma pack(pop)
_Static_assert(sizeof(ZuneMpvChapterV1)==528,"chapter entry ABI");
_Static_assert(offsetof(ZuneMpvChaptersV1,chapters)==48,"chapter header ABI");
_Static_assert(sizeof(ZuneMpvChaptersV1)==540720,"chapter snapshot ABI");
enum {ZMP_CHAPTERS_AVAILABLE=1,ZMP_CHAPTERS_TRUNCATED=2,ZMP_CHAPTERS_PENDING=4};
enum {ZMP_CHAPTER_TITLE_TRUNCATED=1};
/* These helpers require the existing serialized libmpv owner/core lock. */
int ZmpReadChapters(mpv_handle* core,ZuneMpvChaptersV1* out);
int ZmpQueueChapter(mpv_handle* core,int64_t index,uint64_t request);
#endif
