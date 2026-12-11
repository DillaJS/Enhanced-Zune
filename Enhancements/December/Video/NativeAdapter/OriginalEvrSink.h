#ifndef ORIGINAL_EVR_SINK_H
#define ORIGINAL_EVR_SINK_H
#include <windows.h>
#include <stdint.h>
#include <d3d11.h>
/* Integration declaration for the backend port. Implementation is gated on the
   actual original EVR sample/allocator qualification; no GPU/untimed-delivery
   success is asserted by this header. No private Iris producer is involved. */
#ifdef ORIGINAL_EVR_SINK_IMPLEMENTATION
#define OES_API __declspec(dllexport)
#else
#define OES_API __declspec(dllimport)
#endif
#ifdef __cplusplus
extern "C" {
#endif
typedef uintptr_t OriginalEvrSinkHandle;
#pragma pack(push,8)
typedef struct OriginalEvrSinkLease {
 uint32_t cbSize,version,generation,slot;
 uint64_t nonce;
} OriginalEvrSinkLease;
typedef struct OriginalEvrSinkStatus {
 uint32_t cbSize,version,phase;
 int32_t lastHRESULT;
 uint32_t width,height,bufferCount,freeCount,reservedCount,queuedCount,deliveringCount,outstandingSamples;
 uint32_t submitted,returned,deviceLost,flags;
} OriginalEvrSinkStatus;
#pragma pack(pop)
enum OriginalEvrSinkPhase {OES_CREATED=0,OES_DEVICE_READY=1,OES_CONFIGURED=2,OES_RUNNING=3,OES_STOPPING=4,OES_RETIRED=5,OES_FAULT=8};
/* All calls serialized on the backend's render MTA. Native delivery, if needed
   to isolate blocking IMemInputPin.Receive, is internal to the sink. Create
   failures may return a nonzero retained handle; always retire that handle. */
OES_API HRESULT WINAPI OriginalEvrSink_Create(int32_t streamCookie,OriginalEvrSinkHandle* sink);
/* Transfers one AddRef for EACH returned interface. Caller releases these only
   after freeing its mpv render context and before final sink destruction. */
OES_API HRESULT WINAPI OriginalEvrSink_GetWriter11(OriginalEvrSinkHandle,ID3D11Device**,ID3D11DeviceContext**);
OES_API HRESULT WINAPI OriginalEvrSink_Configure(OriginalEvrSinkHandle,uint32_t width,uint32_t height,uint32_t fpsNumerator,uint32_t fpsDenominator);
/* Successful Acquire transfers one AddRef on texture. Caller must Release it
   on ALL paths after mpv's render call. Sink retains its own resource refs.
   A lease is writable only until SubmitUntimed or Cancel consumes it. */
OES_API HRESULT WINAPI OriginalEvrSink_Acquire(OriginalEvrSinkHandle,uint32_t timeoutMs,OriginalEvrSinkLease*,ID3D11Texture2D** texture);
/* A valid lease is CONSUMED by Submit on success OR failure. On failure the
   sink retains its sample/resources for fault retirement; caller MUST NOT
   Cancel after Submit. Caller still releases Acquire's texture AddRef.
   GPU completion precedes delivery. This has no media-PTS/QPC argument: the
   proposed timestamp-less EVR mode MUST be proved before this is implemented.
   Original presenter, not this adapter, owns output scheduling and Iris leases. */
OES_API HRESULT WINAPI OriginalEvrSink_SubmitUntimed(OriginalEvrSinkHandle,const OriginalEvrSinkLease*,uint32_t timeoutMs);
OES_API HRESULT WINAPI OriginalEvrSink_Cancel(OriginalEvrSinkHandle,const OriginalEvrSinkLease*,uint32_t timeoutMs);
OES_API HRESULT WINAPI OriginalEvrSink_BeginStop(OriginalEvrSinkHandle);
OES_API HRESULT WINAPI OriginalEvrSink_FinishStop(OriginalEvrSinkHandle,uint32_t timeoutMs);
OES_API HRESULT WINAPI OriginalEvrSink_GetStatus(OriginalEvrSinkHandle,OriginalEvrSinkStatus*);
OES_API HRESULT WINAPI OriginalEvrSink_Destroy(OriginalEvrSinkHandle);
#ifdef __cplusplus
}
#endif
#endif
