import assert from 'node:assert/strict';
import { removeOutOfOrderCues } from './convert.mjs';

// A narration follows the book's reading order. A few words matched far away from it, like a
// running title that reappears in a sentence chapters later, must not pull the reader back.
const word=(sourceIndex,startSeconds,offset=0)=>({sourceIndex,startSeconds,endSeconds:startSeconds+0.2,offset,length:1});
const passages=[];
const add=times=>passages.push({cues:times.map(t=>word(0,t))});
for(let i=0;i<100;i++) add([i*10,i*10+1]);       // passages 0..99, spoken in order
add([905,905.3,905.6]);                          // passage 100: a title matched in the middle of passage 90
for(let i=0;i<100;i++) add([5000+i]);           // passages 101..200: narrated last
for(let i=0;i<50;i++) add([2000+i]);            // passages 201..250: narrated before them, a reordered part

const before=passages.flatMap(p=>p.cues).length;
assert.equal(removeOutOfOrderCues(passages),3);
assert.equal(passages[100].cues.length,0,'the stray title is removed');
assert.equal(passages.flatMap(p=>p.cues).length,before-3,'everything else is kept');
assert.ok(passages.slice(201).every(p=>p.cues.length===1),'a long part narrated out of order is kept');

// Words of one passage keep their order by offset; separate audio files are separate timelines.
const own=[{cues:[word(0,1,0),word(0,2,5),word(1,0,0)]},{cues:[word(1,1,0)]}];
assert.equal(removeOutOfOrderCues(own),0);
console.log('PASS stray words far outside the reading order are dropped, long reordered parts kept');
