namespace ZuneMusic;

// File containers for the Music reader. Playlists, redirectors, generated
// inputs and network protocols belong to their original Zune paths, rather
// than being followed by an apparently ordinary local audio file.
internal static class LocalAudioInput
{
    internal const string Protocols = "file";
    internal const string Formats = "aac,ac3,aiff,amr,ape,asf,au,caf,dsf,dts,dtshd,eac3,flac,iff,loas,matroska,webm,mov,mp4,m4a,3gp,3g2,mj2,mp3,mpc,mpc8,mpeg,mpegts,mpegtsraw,ogg,oma,rm,shn,tak,tta,voc,w64,wav,wv,xwma";
}
