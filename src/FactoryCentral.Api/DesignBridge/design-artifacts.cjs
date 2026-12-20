"use strict";
// Public-safe immutable design bundle verification. No execution of design content.
const {execFileSync}=require("node:child_process"),path=require("node:path"),{hash,validatePng,validatePlan}=require("./visual-qa.cjs");
const ROOT="knowledge/design-artifacts/", slug=/^[a-z0-9][a-z0-9-]{0,79}$/, hex=/^[a-f0-9]{64}$/;
const must=(v,m)=>{if(!v)throw Error(m)};
const str=(v,n=2000)=>typeof v==="string"&&v.trim().length>0&&v.length<=n;
const exact=(obj,keys)=>obj&&typeof obj==="object"&&!Array.isArray(obj)&&Object.keys(obj).sort().join()===keys.slice().sort().join();
const int=(n,min,max)=>Number.isInteger(n)&&n>=min&&n<=max;
const rootOf=p=>{const m=/^knowledge\/design-artifacts\/([a-z0-9][a-z0-9-]{0,79})\/([a-z0-9][a-z0-9-]{0,79})\/manifest\.json$/.exec(p);must(m,"Invalid design manifest path");return {project:m[1],id:m[2],folder:path.posix.dirname(p)}};
const readBytes=(read,p)=>{const b=read(p);must(Buffer.isBuffer(b),"Design file bytes required: "+p);return b};
function validateManifest(manifestPath,read,expectedHash){
 const {project,id,folder}=rootOf(manifestPath),mb=readBytes(read,manifestPath);
 must(mb.length<=128*1024,"Design manifest too large");const digest=hash(mb);
 if(expectedHash!==undefined)must(hex.test(expectedHash)&&digest===expectedHash,"Design manifest SHA-256 mismatch");
 const m=JSON.parse(mb.toString("utf8"));
 must(exact(m,["schemaVersion","projectId","designId","intent","visualTarget","assets"])&&m.schemaVersion==="1.0"&&m.projectId===project&&m.designId===id,"Invalid design manifest identity/schema");
 must(exact(m.intent,["goal","referencePatterns","exclusions"])&&str(m.intent.goal)&&Array.isArray(m.intent.referencePatterns)&&m.intent.referencePatterns.length&&m.intent.referencePatterns.every(x=>str(x,250))&&Array.isArray(m.intent.exclusions)&&m.intent.exclusions.every(x=>str(x,250)),"Incomplete design intent");
 const t=m.visualTarget;must(exact(t,["specPath","specSha256","referencePath","referenceSha256"])&&hex.test(t.specSha256)&&hex.test(t.referenceSha256),"Invalid visual target binding");
 const tm="VISUAL_QA_REQUIRED spec="+t.specPath+" sha256="+t.specSha256+" reference="+t.referencePath+" sha256="+t.referenceSha256;
 validatePlan({tasks:[{id:"bundle",technicalRequirements:[tm]}]},read);
 const spec=JSON.parse(readBytes(read,t.specPath).toString("utf8"));
 const seen=new Set(),caseKeys=new Set(),targets=new Set(),assetHashes=new Set();let total=0;
 must(Array.isArray(m.assets)&&m.assets.length>=1&&m.assets.length<=100,"Invalid image count");
 for(const a of m.assets){
  must(exact(a,["path","sha256","screen","state","width","height","theme","kind"])&&typeof a.path==="string"&&/^images\/[a-z0-9][a-z0-9-]{0,119}\.png$/.test(a.path)&&hex.test(a.sha256)&&spec.screens.includes(a.screen)&&[a.screen,...spec.extraStates].includes(a.state)&&spec.themes.includes(a.theme)&&int(a.width,1,4096)&&int(a.height,1,4096)&&["target","supporting"].includes(a.kind),"Invalid design image metadata");
  must(spec.viewports.some(v=>v.width===a.width&&v.height===a.height),"Image viewport not in visual spec");
  const k=[a.screen,a.state,a.width,a.height,a.theme,a.kind].join("/");must(!seen.has(a.path)&&!caseKeys.has(k)&&!assetHashes.has(a.sha256),"Duplicate design image/path/case");seen.add(a.path);caseKeys.add(k);assetHashes.add(a.sha256);
  const b=readBytes(read,folder+"/"+a.path);total+=b.length;must(b.length<=8*1024*1024&&total<=64*1024*1024,"Design asset size limit exceeded");must(hash(b)===a.sha256,"Design image SHA-256 mismatch: "+a.path);validatePng(b,a.width,a.height);
  if(a.kind==="target"&&a.state===a.screen)targets.add(a.screen);
 }
 must(spec.screens.every(s=>targets.has(s)),"Missing approved target image for a core screen");
 return {manifestPath,manifestSha256:digest,projectId:project,designId:id,visualTarget:t,screens:spec.screens,assets:m.assets.map(a=>({...a,path:folder+"/"+a.path}))};
}
function validateDesignPlan(draft,read,requireManifest=true){
 const out=[];
 for(const task of draft.tasks||[]){
  const reqs=task.technicalRequirements||[],visual=reqs.filter(x=>typeof x==="string"&&x.startsWith("VISUAL_QA_REQUIRED")),markers=reqs.filter(x=>typeof x==="string"&&x.startsWith("DESIGN_ARTIFACTS_REQUIRED"));
  if(!markers.length){must(!requireManifest||!visual.length,"New visual tasks require DESIGN_ARTIFACTS_REQUIRED");continue}
  must(markers.length===1&&visual.length===1,"Design marker requires exactly one visual target marker");
  const m=/^DESIGN_ARTIFACTS_REQUIRED manifest=(knowledge\/design-artifacts\/[a-z0-9-]+\/[a-z0-9-]+\/manifest\.json) sha256=([a-f0-9]{64}) screens=([a-z0-9-]+(?:,[a-z0-9-]+)*)$/.exec(markers[0]);must(m,"Invalid design artifact marker");
  const d=validateManifest(m[1],read,m[2]),s=m[3].split(",");
  must(d.projectId===draft.projectId&&s.length===new Set(s).size&&s.every(x=>d.screens.includes(x)),"Wrong project or screen mapping");
  const t=d.visualTarget;must(visual[0]==="VISUAL_QA_REQUIRED spec="+t.specPath+" sha256="+t.specSha256+" reference="+t.referencePath+" sha256="+t.referenceSha256,"Design and visual target mismatch");
  // All mapped screenshots are carried through to Central; other bundle assets remain immutable.
  out.push({taskId:task.id,knowledgeCommit:draft.knowledgeCommit,manifestPath:d.manifestPath,manifestSha256:d.manifestSha256,screens:s,assets:d.assets.filter(a=>s.includes(a.screen))});
 }
 return out;
}
const git=(...args)=>execFileSync("git",args,{maxBuffer:96*1024*1024,stdio:["ignore","pipe","pipe"]});
const pinnedHasContract=ref=>{try{git("cat-file","-e",ref+":scripts/design-artifacts.cjs");return true}catch{return false}};
const pinnedRead=(ref,p)=>{const mode=git("ls-tree",ref,"--",p).toString();must(/^100644 blob [a-f0-9]{40}\t/.test(mode),"Design artifact must be a regular Git file: "+p);return git("show",ref+":"+p)};
function checkAppendOnly(base,head="HEAD"){
 const parts=git("diff","--name-status","--no-renames","-z",base,head,"--",ROOT).toString().split("\0").filter(Boolean),folders=new Set();
 for(let i=0;i<parts.length;i+=2){const status=parts[i],p=parts[i+1];must(status==="A","Design bundles are append-only: "+p);const match=/^(knowledge\/design-artifacts\/[a-z0-9-]+\/[a-z0-9-]+)\/(manifest\.json|images\/[a-z0-9-]+\.png)$/.exec(p);must(match,"Invalid design bundle file: "+p);folders.add(match[1]);}
 for(const folder of folders){must(!git("ls-tree","-r","--name-only",base,"--",folder+"/").toString().trim(),"Existing design bundle is immutable: "+folder);
  const d=validateManifest(folder+"/manifest.json",p=>pinnedRead(head,p));
  const actual=git("ls-tree","-r","--name-only",head,"--",folder+"/").toString().trim().split("\n").sort(),expected=[d.manifestPath,...d.assets.map(a=>a.path)].sort();
  must(JSON.stringify(actual)===JSON.stringify(expected),"Unlisted or missing design bundle assets");
 }
 return folders.size;
}
module.exports={validateManifest,validateDesignPlan,pinnedHasContract,pinnedRead,checkAppendOnly};
if(require.main===module){try{const base=process.env.INBOX_BASE_SHA;if(base&&!/^0{40}$/.test(base)){must(/^[a-f0-9]{40}$/.test(base),"Invalid base SHA");console.log("PASS: "+checkAppendOnly(base)+" new immutable design bundles")}else console.log("PASS: no base diff to inspect")}catch(e){console.error(e.message);process.exitCode=1}}
