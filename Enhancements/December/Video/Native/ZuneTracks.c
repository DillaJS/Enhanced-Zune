#include <stddef.h>
#include "ZuneTracks.h"
#include <string.h>
#include <wchar.h>
static const mpv_node* Field(const mpv_node* n,const char* name){if(!n||n->format!=MPV_FORMAT_NODE_MAP||!n->u.list||n->u.list->num<0||n->u.list->num>4096)return NULL;for(int i=0;i<n->u.list->num;i++)if(n->u.list->keys[i]&&!strcmp(n->u.list->keys[i],name))return &n->u.list->values[i];return NULL;}
static const char* Text(const mpv_node* n,const char* name){n=Field(n,name);return n&&n->format==MPV_FORMAT_STRING&&n->u.string?n->u.string:"";}
static int Flag(const mpv_node* n,const char* name){n=Field(n,name);return n&&n->format==MPV_FORMAT_FLAG&&n->u.flag;}
static int64_t Number(const mpv_node* n,const char* name){n=Field(n,name);return n&&n->format==MPV_FORMAT_INT64?n->u.int64:0;}
static void Wide(wchar_t* out,int capacity,const char* text){out[0]=0;if(!text||strnlen(text,4096)>=4096)return;wchar_t temp[4096];int n=MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,text,-1,temp,4096);if(n<=0)return;int size=n-1;if(size>=capacity)size=capacity-1;if(size>0&&temp[size-1]>=0xd800&&temp[size-1]<=0xdbff)--size;memcpy(out,temp,size*sizeof(wchar_t));out[size]=0;}
static uint32_t Kind(const mpv_node* n){const char* type=Text(n,"type");return !strcmp(type,"audio")?ZMP_AUDIO:!strcmp(type,"sub")?ZMP_SUBTITLE:0;}
int ZmpReadTracks(mpv_handle* core,ZuneMpvTracksV1* out){
 mpv_node node={0};int rc=mpv_get_property(core,"track-list",MPV_FORMAT_NODE,&node);if(rc<0)return rc;
 if(node.format!=MPV_FORMAT_NODE_ARRAY||!node.u.list||node.u.list->num<0||node.u.list->num>4096){mpv_free_node_contents(&node);return MPV_ERROR_PROPERTY_FORMAT;}
 for(int i=0;i<node.u.list->num;i++){const mpv_node* n=&node.u.list->values[i];uint32_t type=Kind(n);int64_t id=Number(n,"id");if(!type||id<=0)continue;
  uint32_t flags=(Flag(n,"selected")?ZMP_TRACK_SELECTED:0)|(Flag(n,"default")?ZMP_TRACK_DEFAULT:0)|(Flag(n,"external")?ZMP_TRACK_EXTERNAL:0)|(Flag(n,"forced")?ZMP_TRACK_FORCED:0)|(Flag(n,"hearing-impaired")?ZMP_TRACK_HEARING:0)|(Flag(n,"visual-impaired")?ZMP_TRACK_VISUAL:0);
  if(flags&ZMP_TRACK_SELECTED){if(type==ZMP_AUDIO)out->audioId=id;else out->subtitleId=id;}
  if(out->count>=ZMP_TRACK_MAX){out->flags|=ZMP_TRACKS_TRUNCATED;continue;}
  ZuneMpvTrackV1* t=&out->tracks[out->count++];t->id=id;t->type=type;t->flags=flags;int64_t value=Number(n,"demux-channel-count");t->channels=value>0&&value<=128?(uint32_t)value:0;value=Number(n,"demux-samplerate");t->sampleRate=value>0&&value<=768000?(uint32_t)value:0;
  Wide(t->title,128,Text(n,"title"));Wide(t->language,32,Text(n,"lang"));Wide(t->codec,32,Text(n,"codec"));
 }
 mpv_free_node_contents(&node);return 0;
}
int ZmpValidTrack(mpv_handle* core,uint32_t type,int64_t id){if(type==ZMP_SUBTITLE&&id==0)return 1;if(id<=0||(type!=ZMP_AUDIO&&type!=ZMP_SUBTITLE))return 0;mpv_node n={0};int rc=mpv_get_property(core,"track-list",MPV_FORMAT_NODE,&n);if(rc<0)return 0;int found=0;if(n.format==MPV_FORMAT_NODE_ARRAY&&n.u.list&&n.u.list->num>=0&&n.u.list->num<=4096){for(int i=0;i<n.u.list->num;i++)if(Kind(&n.u.list->values[i])==type&&Number(&n.u.list->values[i],"id")==id){found=1;break;}}mpv_free_node_contents(&n);return found;}int ZmpQueueTrack(mpv_handle* core,uint32_t type,int64_t id,uint64_t request){if(!ZmpValidTrack(core,type,id))return MPV_ERROR_INVALID_PARAMETER;if(type==ZMP_SUBTITLE&&id==0){const char* off="no";return mpv_set_property_async(core,request,"sid",MPV_FORMAT_STRING,&off);}return mpv_set_property_async(core,request,type==ZMP_AUDIO?"aid":"sid",MPV_FORMAT_INT64,&id);}
int ZmpQueueSubtitleFile(mpv_handle* core,const char* localPath,uint64_t request){const char* args[]={"sub-add",localPath,"select",NULL};return mpv_command_async(core,request,args);}
