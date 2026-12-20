"use strict";
// Verify evidence structure and actual screenshot bytes. Trust the independently
// authenticated reviewer/runner context supplied by Central, never candidate PR data.
const fs=require("node:fs"),path=require("node:path"),crypto=require("node:crypto"),zlib=require("node:zlib");
const hash=b=>crypto.createHash("sha256").update(b).digest("hex");
const hex=x=>typeof x==="string"&&/^[a-f0-9]{64}$/.test(x);
const sha=x=>typeof x==="string"&&/^[a-f0-9]{40}$/.test(x);
const must=(x,m)=>{if(!x)throw Error(m)};
const key=(s,w,h,t)=>s+"/"+w+"x"+h+"/"+t;
function matrix(spec){
 const cases=[];
 for(const s of spec.screens)for(const v of spec.viewports)for(const t of spec.themes)cases.push({key:key(s,v.width,v.height,t),state:s,...v,theme:t,reference:true});
 for(const s of spec.extraStates)for(const [v,t] of [[spec.viewports.at(-1),spec.themes[0]],[spec.viewports[0],spec.themes.at(-1)]])cases.push({key:key(s,v.width,v.height,t),state:s,...v,theme:t,reference:false});
 must(cases.length>0&&new Set(cases.map(x=>x.key)).size===cases.length,"Invalid/duplicate matrix");
 return cases;
}
function crc32(b){let c=0xffffffff;for(const v of b){c^=v;for(let i=0;i<8;i++)c=(c>>>1)^(c&1?0xedb88320:0)}return (c^0xffffffff)>>>0}
function validatePng(b,w,h){
 must(b.length>45&&b.length<=32*1024*1024&&b.subarray(0,8).equals(Buffer.from("89504e470d0a1a0a","hex")),"Invalid PNG signature/size");
 let pos=8,header=false,end=false,parts=[],channels=0;while(pos+12<=b.length){const n=b.readUInt32BE(pos),next=pos+n+12;must(next<=b.length,"Truncated PNG");const type=b.toString("ascii",pos+4,pos+8),data=b.subarray(pos+8,pos+8+n);must(crc32(b.subarray(pos+4,pos+8+n))===b.readUInt32BE(pos+8+n),"Invalid PNG CRC");if(type==="IHDR"){must(!header&&pos===8&&n===13&&data.readUInt32BE(0)===w&&data.readUInt32BE(4)===h&&data[8]===8&&[2,6].includes(data[9])&&data[10]===0&&data[11]===0&&data[12]===0,"Invalid PNG viewport/format");channels=data[9]===2?3:4;header=true}else if(type==="IDAT")parts.push(data);else if(type==="IEND"){must(n===0&&next===b.length,"Invalid PNG ending");end=true;break}pos=next}
 must(header&&end&&parts.length,"Incomplete PNG");const stride=1+w*channels,total=stride*h;const pixels=zlib.inflateSync(Buffer.concat(parts),{maxOutputLength:total});must(pixels.length===total,"Invalid PNG pixel data");for(let i=0;i<h;i++)must(pixels[i*stride]<=4,"Invalid PNG scanline");
}
function png(root,entry,w,h){
 must(entry&&typeof entry.path==="string"&&/^[a-zA-Z0-9_-]+\.png$/.test(entry.path)&&hex(entry.sha256),"Invalid screenshot reference");
 const file=path.join(root,entry.path);must(fs.lstatSync(file).isFile(),"Screenshot is not a regular file");
 const b=fs.readFileSync(file);validatePng(b,w,h);
 must(hash(b)===entry.sha256,"Screenshot hash mismatch");return b;
}
function validatePlan(draft,readPinned){
 const markers=[];
 for(const t of draft.tasks||[]){
  const lines=(t.technicalRequirements||[]).filter(x=>typeof x==="string"&&x.startsWith("VISUAL_QA_REQUIRED"));
  if(!lines.length)continue;
  must(lines.length===1,"Duplicate visual target marker");
  const m=/^VISUAL_QA_REQUIRED spec=(knowledge\/design-targets\/[a-z0-9-]+\/spec\.json) sha256=([a-f0-9]{64}) reference=(knowledge\/design-targets\/[a-z0-9-]+\/[a-z0-9-]+\.(?:html|png)) sha256=([a-f0-9]{64})$/.exec(lines[0]);must(m,"Invalid visual target marker");
  const [,sp,sh,rp,rh]=m;must(path.dirname(sp)===path.dirname(rp),"Visual target path mismatch");
  const sb=readPinned(sp),rb=readPinned(rp);must(hash(sb)===sh&&hash(rb)===rh,"Pinned visual target hash mismatch");
  const spec=JSON.parse(sb.toString("utf8"));must(spec.schemaVersion==="1.0"&&spec.reference===path.basename(rp)&&spec.screens?.length&&spec.viewports?.length>=3&&spec.themes?.length>=2&&spec.checks?.length&&spec.regions?.length&&spec.extraStates?.length,"Incomplete visual target spec");
  markers.push({taskId:t.id,specPath:sp,specSha256:sh,referencePath:rp,referenceSha256:rh,caseCount:matrix(spec).length});
 }
 return markers;
}
function verify({spec,specBytes,referenceBytes,receipt,context,artifactDir}){
 must(spec.schemaVersion==="1.0"&&spec.screens?.length&&spec.viewports?.length>=3&&spec.themes?.length>=2&&spec.checks?.length&&spec.extraStates?.length,"Incomplete visual spec");
 must(context&&sha(context.headSha)&&sha(context.baseSha)&&hex(context.payloadHash)&&hex(context.specSha256)&&hex(context.referenceSha256)&&typeof context.requirementId==="string"&&typeof context.taskId==="string"&&typeof context.captureRunId==="string"&&typeof context.reviewerId==="string"&&context.independentReview===true&&context.reviewerId!==context.workerId,"Independent trusted run/review context required");
 for(const k of ["headSha","baseSha","payloadHash","specSha256","referenceSha256","requirementId","taskId","captureRunId","reviewerId"])must(receipt[k]===context[k],"Stale or mismatched evidence: "+k);
 must(hash(specBytes)===context.specSha256&&hash(referenceBytes)===context.referenceSha256,"Approved visual target changed");
 must(receipt.schemaVersion==="1.0"&&receipt.verdict==="PASS"&&Array.isArray(receipt.issues)&&receipt.issues.length===0,"Unresolved visual issue");
 const cases=matrix(spec),by=new Map();must(Array.isArray(receipt.captures)&&receipt.captures.length===cases.length,"Incomplete capture matrix");
 for(const c of receipt.captures){must(!by.has(c.key),"Duplicate capture");by.set(c.key,c)}
 const paths=new Set(),actualHashes=new Set();
 for(const e of cases){
  const c=by.get(e.key);must(c&&c.state===e.state&&c.width===e.width&&c.height===e.height&&c.theme===e.theme,"Missing or wrong capture: "+e.key);
  must(c.verdict==="PASS"&&c.checks&&Object.keys(c.checks).length===spec.checks.length&&spec.checks.every(k=>c.checks[k]===true)&&Array.isArray(c.issues)&&!c.issues.length,"Review failed: "+e.key);
  must(!paths.has(c.actual?.path),"Reused screenshot");paths.add(c.actual?.path);must(!actualHashes.has(c.actual?.sha256),"Reused actual screenshot bytes");actualHashes.add(c.actual?.sha256);png(artifactDir,c.actual,e.width,e.height);
  if(e.reference){must(!paths.has(c.reference?.path),"Reused reference screenshot");paths.add(c.reference?.path);png(artifactDir,c.reference,e.width,e.height);
   must(Array.isArray(c.geometry)&&c.geometry.length===spec.regions.length&&new Set(c.geometry.map(g=>g.region)).size===spec.regions.length&&spec.regions.every(r=>c.geometry.some(g=>g.region===r))&&c.geometry.every(g=>typeof g.region==="string"&&["x","y","width","height"].every(k=>Number.isFinite(g.actual?.[k])&&Number.isFinite(g.target?.[k])&&Math.abs(g.actual[k]-g.target[k])<=8)),"Geometry outside tolerance: "+e.key);
  }
 }
 return {verdict:"PASS",headSha:context.headSha,captures:cases.length,requirementId:context.requirementId,scope:"visual-evidence-verified; independent reviewer identity must be authenticated by caller"};
}
module.exports={matrix,verify,hash,crc32,validatePlan,validatePng};
if(require.main===module){try{const [specFile,referenceFile,receiptFile,contextFile,artifactDir]=process.argv.slice(2);const specBytes=fs.readFileSync(specFile),referenceBytes=fs.readFileSync(referenceFile);console.log(JSON.stringify(verify({spec:JSON.parse(specBytes),specBytes,referenceBytes,receipt:JSON.parse(fs.readFileSync(receiptFile)),context:JSON.parse(fs.readFileSync(contextFile)),artifactDir}),null,2))}catch(e){console.error("NEED_FIX: "+e.message);process.exitCode=1}}
