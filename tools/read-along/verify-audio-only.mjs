import assert from 'node:assert/strict';
import { readdir, readFile, mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { ctcAlign } from '@storyteller-platform/align';
import { convert } from './convert.mjs';

// Storyteller inserts audio-only documents into the aligned spine and numbers its report by that
// spine, so every chapter after one sits one place later than in the original EPUB. Its cues must
// not be judged by the audio-only document's (empty) report entry.
const base=path.resolve('tools/read-along/sample');
const cacheRoot=path.join(base,'cache');
const cached=(await readdir(cacheRoot)).find(name=>/^[0-9a-f]{64}$/.test(name));
assert.ok(cached,'Run create-sample.ps1 and verify.mjs once to create the sample cache');
const work=path.join(cacheRoot,cached);
const scratch=await mkdtemp(path.join(tmpdir(),'audibly-audio-only-'));
try {
  const marked=path.join(work,'marked.epub'),aligned=path.join(scratch,'aligned.epub'),reports=path.join(scratch,'report.json');
  // existing emissions: no speech inference is started by this test
  await ctcAlign(marked,aligned,path.join(work,'emissions'),path.join(work,'audio'),{granularity:'word',primaryLocale:new Intl.Locale('en'),reportsPath:reports});
  const report=JSON.parse(await readFile(reports,'utf8'));
  const cueCount=async r=>(await convert(path.join(base,'book.epub'),marked,aligned,[{stagedName:'000000.wav',index:0}],r)).flatMap(p=>p.cues).length;

  const plain=await cueCount(report);
  assert.ok(plain>0);
  const withAudioOnly=structuredClone(report);
  withAudioOnly.spine=[{index:0,href:'storyteller-audio-1.xhtml',status:'audio-only',score:null},
    ...report.spine.map(s=>({...s,index:s.index+1}))];
  assert.equal(await cueCount(withAudioOnly),plain);
  console.log(`PASS chapters after an audio-only document keep their ${plain} cues`);
} finally {
  await rm(scratch,{recursive:true,force:true});
}
