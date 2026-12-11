// Development-only control: reproduce the prior B decoder from existing WAV excerpts.
use bliss_audio::decoder::{Decoder,DefaultDecoder};
use std::{env,fs,io::Write,path::Path};
fn main()->Result<(),Box<dyn std::error::Error>>{
    let args:Vec<_>=env::args().collect();
    let input=Path::new(&args[1]);let output=Path::new(&args[2]);fs::create_dir_all(output)?;
    for entry in fs::read_dir(input)? {
        let path=entry?.path();if path.extension().map_or(false,|x|x=="wav") {
            let decoded=DefaultDecoder::decode(&path)?;
            let mut file=std::io::BufWriter::new(fs::File::create(output.join(path.file_stem().unwrap()).with_extension("f32"))?);
            for sample in decoded.sample_array {file.write_all(&sample.to_le_bytes())?;}
        }
    }Ok(())
}
