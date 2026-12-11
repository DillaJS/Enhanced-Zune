use bliss_audio::{AnalysisOptions, FeaturesVersion, Song};
use serde_json::{json, Value};
use std::{env, fs::File, io::{self, BufRead, Read, Write}, panic, time::Instant};

const MAX_LINE: usize = 32768;
const DEFAULT_MAX_SAMPLES: usize = 22050 * 900;
fn error(code: &str, detail: &str) -> Value { json!({"status":code,"detail":detail}) }

fn analyze(v: &Value, cap: usize) -> Value {
    if v["sample_rate"].as_u64()!=Some(22050) || v["channels"].as_u64()!=Some(1) {
        return error("invalid_format", "Expected mono 22050Hz little-endian IEEE float32 PCM");
    }
    let Some(path)=v["pcm_path"].as_str() else { return error("invalid_request", "pcm_path is required"); };
    if !(v["track_id"].is_string() || v["track_id"].is_i64()) || v["fingerprint"].is_null() || !v["request_id"].is_string() {
        return error("invalid_request", "request_id string, track_id string/integer and non-null fingerprint required");
    }
    let mut file=match File::open(path) {Ok(f)=>f,Err(e)=>return error("input_unavailable", &e.to_string())};
    let size=match file.metadata(){Ok(m) if m.is_file()=>m.len(),_=>return error("invalid_input","Input must be a regular file")};
    if size%4!=0 {return error("invalid_input","PCM byte count must be divisible by four");}
    let count=(size/4) as usize;
    if count>cap {return error("input_too_large","PCM exceeds configured sample bound");}
    if count<8192 {return error("too_short","Bliss requires at least 8192 samples");}
    // Read directly into the single float allocation; no second full-file byte buffer.
    let mut samples=vec![0f32;count];
    let mut block=[0u8;16384]; let mut pos=0;
    while pos<count {
        let n=(count-pos).min(block.len()/4);
        if let Err(e)=file.read_exact(&mut block[..n*4]) {return error("input_changed",&e.to_string());}
        for i in 0..n {samples[pos+i]=f32::from_le_bytes(block[i*4..i*4+4].try_into().unwrap());}
        pos+=n;
    }
    let mut extra=[0u8;1];
    if file.read(&mut extra).unwrap_or(1)!=0 {return error("input_changed","PCM size changed during read");}
    if samples.iter().any(|x|!x.is_finite()) {return error("invalid_samples","NaN or infinity in PCM");}
    if samples.iter().all(|x|*x==0.0) {return error("silence","All PCM samples are zero");}
    let start=Instant::now();
    let result=panic::catch_unwind(||Song::analyze_with_options(&samples,&AnalysisOptions {features_version:FeaturesVersion::Version2,..AnalysisOptions::default()}));
    match result {
        Ok(Ok(analysis))=>{
            let f=analysis.as_vec();
            if f.len()!=23 || f.iter().any(|x|!x.is_finite()){return error("analysis_failed","Nonfinite or wrong-size features");}
            json!({"status":"ok","features_version":2,"features":f,"sample_count":count,"audio_seconds":count as f64/22050.0,"analysis_wall_seconds":start.elapsed().as_secs_f64()})
        },
        Ok(Err(e))=>error("analysis_failed", &e.to_string()),
        Err(_)=>error("analysis_failed","Bliss analysis panicked"),
    }
}

fn main() -> io::Result<()> {
    // A hard process cap is explicit and caller configurable; it never truncates audio.
    let cap=env::args().nth(1).and_then(|a|a.parse::<usize>().ok()).unwrap_or(DEFAULT_MAX_SAMPLES);
    let stdin=io::stdin(); let mut input=stdin.lock(); let stdout=io::stdout(); let mut out=stdout.lock();
    loop {
        let mut bytes=Vec::new();
        let n=input.by_ref().take((MAX_LINE+1) as u64).read_until(b'\n',&mut bytes)?;
        if n==0 {break;}
        if n>MAX_LINE {writeln!(out,"{}",error("invalid_request","Request line exceeds 32768 bytes; worker exiting"))?;out.flush()?;break;}
        let response=match serde_json::from_slice::<Value>(&bytes) {
            Ok(v)=>{let mut r=analyze(&v,cap);for key in ["request_id","track_id","fingerprint"]{r[key]=v[key].clone();}r},
            Err(_)=>error("invalid_request","Expected one JSON request per line"),
        };
        writeln!(out,"{}",response)?;out.flush()?;
    }
    Ok(())
}
