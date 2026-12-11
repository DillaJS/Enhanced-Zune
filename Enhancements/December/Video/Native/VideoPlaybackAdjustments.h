#ifndef ZUNE_VIDEO_PLAYBACK_ADJUSTMENTS_H
#define ZUNE_VIDEO_PLAYBACK_ADJUSTMENTS_H

enum ZmpVideoAdjustment {
 ZMP_RESET_ADJUSTMENTS = 0,
 ZMP_BRIGHTNESS, ZMP_GAMMA, ZMP_CONTRAST, ZMP_SATURATION, ZMP_ZOOM,
 ZMP_ASPECT, ZMP_AUDIO_DELAY_MS, ZMP_DEBAND, ZMP_DEINTERLACE,
 ZMP_SUBTITLE_DELAY_MS
};

typedef struct VideoAspectState {
 uint32_t width,height;
 double restore;
 int locked;
} VideoAspectState;

static int VideoAdjustmentValid(uint32_t control,double value){
 if(!isfinite(value))return 0;
 switch(control){
  case ZMP_BRIGHTNESS: case ZMP_GAMMA: case ZMP_CONTRAST: case ZMP_SATURATION:
   return value>=-100&&value<=100;
  case ZMP_ZOOM:
   return value>=-2&&value<=2;
  case ZMP_ASPECT:
   return value==0||(value>=0.5&&value<=4);
  case ZMP_AUDIO_DELAY_MS: case ZMP_SUBTITLE_DELAY_MS:
   return value>=-600000&&value<=600000;
  case ZMP_DEBAND: case ZMP_DEINTERLACE:
   return value==0||value==1;
  default:
   return 0;
 }
}

/* Shared with the private renderer qualification. Setters use mpv's actual
   property types and report the value accepted by mpv. */
static int VideoAdjustment(mpv_handle* core,uint32_t control,const double* request,double* actual){
 static const char* const names[]={
  NULL,"brightness","gamma","contrast","saturation","video-zoom",
  "video-aspect-override","audio-delay","deband","deinterlace","sub-delay"
 };
 if(!control||control>=sizeof(names)/sizeof(names[0])||!actual)return MPV_ERROR_INVALID_PARAMETER;
 if(request&&!VideoAdjustmentValid(control,*request))return MPV_ERROR_INVALID_PARAMETER;
 const char* name=names[control];
 int result=0;
 if(control<=ZMP_SATURATION){
  int64_t value=request?llround(*request):0;
  if(request)result=mpv_set_property(core,name,MPV_FORMAT_INT64,&value);
  if(result>=0)result=mpv_get_property(core,name,MPV_FORMAT_INT64,&value);
  if(result>=0)*actual=(double)value;
 }else if(control==ZMP_DEBAND||control==ZMP_DEINTERLACE){
  int value=request&&*request!=0;
  if(request)result=mpv_set_property(core,name,MPV_FORMAT_FLAG,&value);
  if(result>=0)result=mpv_get_property(core,name,MPV_FORMAT_FLAG,&value);
  if(result>=0)*actual=value!=0;
 }else{
  double scale=(control==ZMP_AUDIO_DELAY_MS||control==ZMP_SUBTITLE_DELAY_MS)?1000.0:1.0;
  double value=request?*request/scale:0;
  if(request){
   if(control==ZMP_ASPECT&&value==0)result=mpv_set_property_string(core,name,"no");
   else result=mpv_set_property(core,name,MPV_FORMAT_DOUBLE,&value);
  }
  if(result>=0)result=mpv_get_property(core,name,MPV_FORMAT_DOUBLE,&value);
  if(result>=0)*actual=control==ZMP_ASPECT&&value<=0?0:value*scale;
 }
 return result;
}

static inline void ResetVideoAdjustments(mpv_handle* core,VideoAspectState* aspect,double* currentAspect){
 const double neutral=0;
 aspect->restore=0;
 for(uint32_t control=ZMP_BRIGHTNESS;control<=ZMP_SUBTITLE_DELAY_MS;control++){
  double actual;
  if(VideoAdjustment(core,control,&neutral,&actual)>=0&&control==ZMP_ASPECT)
   *currentAspect=actual;
 }
}

/* Iris allocates its presentation at the first natural display size. Keep that
   rectangle while mpv adjusts the picture inside it. A remembered aspect
   therefore waits until we have the new video's default geometry. */
static inline void PreserveVideoGeometry(mpv_handle* core,VideoAspectState* state,double* aspect,
                                         uint32_t* width,uint32_t* height){
 if(*aspect!=0&&state->width&&state->height)state->locked=1;
 if(state->locked){
  *width=state->width;
  *height=state->height;
 }else if(*width&&*height){
  state->width=*width;
  state->height=*height;
  if(state->restore!=0){
   VideoAdjustment(core,ZMP_ASPECT,&state->restore,aspect);
   state->restore=0;
   if(*aspect!=0)state->locked=1;
  }
 }
}
#endif
