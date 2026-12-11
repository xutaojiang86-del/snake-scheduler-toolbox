(() => {
  "use strict";
  const $ = id => document.getElementById(id);
  const bridge = window.chrome && window.chrome.webview;
  let info = {cores:[],processes:[]}, mode = "s1", running = false, busy = false, admin = false, backup = false, held = false;
  let chosen = new Set(), reserved = new Set(), populated = false, noticeId = 0;
  let isolation = {isolation:[],affected:0,skipped:0,exempt:0,pid:0}, settings = null;
  const profileKey="snake-scheduler.profile.v1", priorityFields=["cpu","gpu","memory","io"];
  const naraka="NarakaBladepoint.exe", narakaOption="preset:naraka";
  const presetCores={amd:4,intel:3}, presetPriority={cpu:"4",gpu:"4",memory:"5",io:"2"};
  let profile={}, ready=false, autoPending=false, autoTimer, memoryError=false, topologyChanged=false;
  let targetPreset=false;
  let pendingOptimization=false;
  try { profile=JSON.parse(localStorage.getItem(profileKey)) || {}; } catch (_) { /* Start with defaults. */ }
  const tiers = () => new Set(info.cores.map(c => c.tier));
  const coreName = c => "C"+c.id+(tiers().size>1 ? c.tier===Math.max(...tiers())?" P":" E" : "");
  const logicalCount = () => info.cores.reduce((n,c)=>n+c.logical.length,0);
  const topologyKey = () => info.cores.map(c=>[c.id,c.group,c.tier,...c.logical].join(":")).join("|");
  const samePath = (a,b) => typeof a==="string" && typeof b==="string" && a.toLowerCase()===b.toLowerCase();
  const narakaMatches = () => info.processes.filter(p=>samePath(p.name,naraka));
  const label = p => p.name+" · "+p.pid+(p.title ? " · "+p.title : "");
  const visible = (p, q) => label(p).toLowerCase().includes(q.trim().toLowerCase());
  const opt = (value, text) => new Option(text, String(value));
  function post(cmd, extra = {}) {
    if (!bridge || busy) return;
    busy = true; sync();
    bridge.postMessage({cmd,...extra});
  }
  function showResult(ok,message) {
    const notice=$("notice"), label=ok?"运行成功":"运行失败"+(message?" · "+message:"");
    if(notice.textContent!==label)notice.textContent=label;
    notice.title=message||"";
    notice.parentElement.dataset.result=ok?"success":"failure";
  }
  function showOptimization(ok,message) {
    const node=$("optimize-result");
    node.hidden=false;
    node.textContent=message;
    node.dataset.result=ok===null?"pending":ok?"success":"failure";
  }
  function setMode(value) {
    mode=value==="s2"?"s2":"s1";
    for(const b of document.querySelectorAll("[data-mode]"))b.setAttribute("aria-pressed",String(b.dataset.mode===mode));
  }
  function validIds(ids, available) {
    return new Set(Array.isArray(ids)?ids.filter(id=>available.has(id)):[]);
  }
  function restoreProfile() {
    const compatible=profile.topology===topologyKey();
    topologyChanged=!!profile.topology && !compatible;
    setMode(profile.mode);
    if(compatible) {
      if(Array.isArray(profile.cores))chosen=validIds(profile.cores,new Set(info.cores.map(c=>c.id)));
      reserved=validIds(profile.logicalIds,new Set(info.cores.flatMap(c=>c.logical)));
    }
    $("enforce").checked=profile.enforce===true;
    $("firstHard").checked=profile.firstHard===true;
    for(const id of priorityFields)
      if([...$(id).options].some(o=>o.value===profile[id]))$(id).value=profile[id];
    targetPreset=profile.targetPreset===naraka || (profile.targetPreset==null && !profile.path);
    $("auto-bind").checked=compatible && profile.autoBind===true;
    autoPending=compatible && $("auto-bind").checked && (targetPreset || !!profile.path) && info.groups===1;
    renderCores(compatible?profile.first:undefined,compatible?profile.second:undefined);
    ready=true;
  }
  function saveProfile() {
    if(!ready)return;
    const target=targetProcess();
    const next={topology:topologyKey(),targetPreset:targetPreset?naraka:"",
      path:targetPreset?"":target?target.path:profile.path||"",name:targetPreset?naraka:target?target.name:profile.name||"",
      mode,cores:[...chosen],first:$("first").value,second:$("second").value,logicalIds:[...reserved],
      enforce:$("enforce").checked,firstHard:$("firstHard").checked,autoBind:$("auto-bind").checked};
    for(const id of priorityFields)next[id]=$(id).value;
    profile=next;
    topologyChanged=false;
    try { localStorage.setItem(profileKey,JSON.stringify(profile)); memoryError=false; }
    catch (_) { memoryError=true; }
  }
  function editProfile() {
    autoPending=false;
    clearTimeout(autoTimer);
    saveProfile();
    sync();
  }
  function checkAutoBind() {
    clearTimeout(autoTimer);
    if(!ready || busy || !autoPending)return;
    const r=draft(), matches=targetPreset?narakaMatches():info.processes.filter(p=>samePath(p.path,profile.path));
    if(!matches.length){autoTimer=setTimeout(()=>post("refresh"),3500);return;}
    autoPending=false;
    if(matches.length===1 && r && r.pid===matches[0].pid && !$("apply").disabled)post("apply",{rule:r});
    else sync();
  }
  function applyPreset(vendor) {
    if(!ready || busy || info.groups!==1)return;
    const desired=presetCores[vendor];
    const core=info.cores.find(c=>c.id===desired) || [...info.cores].sort((a,b)=>
      b.tier-a.tier || Number(a.id===0)-Number(b.id===0) || a.id-b.id)[0];
    if(!core)return;
    setMode("s1");
    chosen.add(core.id);
    $("enforce").checked=true;
    $("firstHard").checked=true;
    for(const id of priorityFields)$(id).value=presetPriority[id];
    renderCores(String(core.id));
    editProfile();
    const note=$("preset-note");
    note.textContent=(vendor==="amd"?"AMD":"Intel")+" 预设已填入 · "+(core.id===desired?"首核 "+coreName(core):
      "此设备没有 C"+desired+"，已选 "+coreName(core))+"。";
    note.hidden=false;
  }
  function page(dest) {
    for (const a of document.querySelectorAll(".view")) a.hidden=a.id!==dest;
    for (const b of document.querySelectorAll("[data-view]")) {
      if (b.dataset.view===dest) b.setAttribute("aria-current","page");
      else b.removeAttribute("aria-current");
    }
    window.scrollTo(0,0);
  }
  function renderCores(old1=$("first").value,old2=$("second").value) {
    $("core-grid").replaceChildren();
    for (const c of info.cores) {
      const b=document.createElement("button");
      b.type="button";b.dataset.core=String(c.id);b.textContent=coreName(c);
      b.setAttribute("aria-pressed", String(chosen.has(c.id)));
      const s=document.createElement("span");
      s.textContent="LP "+c.logical.join("/");
      b.append(s);$("core-grid").append(b);
    }
    $("core-count").textContent=chosen.size+" 个物理核 · "+ info.cores.filter(c=>chosen.has(c.id)).reduce((n,c)=>n+c.logical.length,0)+" 个逻辑处理器"+
      (info.groups!==1?" · 当前不支持跨处理器组":"");
    $("fill-cores").textContent=chosen.size===info.cores.length?"清空核心":"全选核心";
    const items=info.cores.filter(c=>chosen.has(c.id)).sort((a,b)=>b.tier-a.tier || a.id-b.id);
    $("first").replaceChildren(...items.map(c=>opt(c.id,coreName(c)+" · LP "+c.logical[0])));
    if (items.some(c=>String(c.id)===old1)) $("first").value=old1;
    updateSecond(items,old2);
    sync();
  }
  function renderIsolation() {
    const panel=$("isolation-grid"), groups=new Map();
    for(const c of info.cores) {
      if(!groups.has(c.tier))groups.set(c.tier,[]);
      groups.get(c.tier).push(c);
    }
    const nodes=[];
    for(const [tier, cores] of [...groups].sort((a,b)=>b[0]-a[0])) {
      const group=document.createElement("section"), title=document.createElement("span"), grid=document.createElement("div");
      group.className="isolation-group";grid.className="core-grid";
      const type=groups.size===1?"":tier===Math.max(...groups.keys())?"P":"E";
      const entries=cores.flatMap(c=>c.logical.map(lp=>({lp,c}))).sort((a,b)=>a.c.group-b.c.group||a.lp-b.lp);
      title.textContent=(type==="P"?"P 核 · 性能":type==="E"?"E 核 · 能效":"逻辑线程")+" / "+entries.length+" 个 LP";
      for(const {lp,c} of entries) {
        const button=document.createElement("button"), name=document.createElement("span"), detail=document.createElement("span");
        const lpLabel=info.groups===1?"LP "+lp:"G"+c.group+" · LP "+lp;
        button.type="button";button.dataset.isolateLp=String(lp);button.title=lpLabel+" · 物理核 C"+c.id;
        button.setAttribute("aria-label", "隔离 "+lpLabel+"（物理核 C"+c.id+"）");
        button.setAttribute("aria-pressed",String(info.groups===1 && reserved.has(lp)));
        name.className="lp-name";name.textContent=lpLabel+(type?" · "+type:"");
        detail.textContent="物理 C"+c.id;
        button.append(name,detail);grid.append(button);
      }
      group.append(title,grid);nodes.push(group);
    }
    panel.replaceChildren(...nodes);
    sync();
  }
  function updateSecond(items = info.cores.filter(c=>chosen.has(c.id)), old = $("second").value) {
    const rest=items.filter(c=>c.id!==Number($("first").value));
    $("second").replaceChildren(...rest.map(c=>opt(c.id,coreName(c)+" · LP "+c.logical[0])));
    if (rest.some(c=>String(c.id)===old)) $("second").value=old;
  }
  function processList(autoSelect=false) {
    const selected=$("process").value;
    const preferred=info.processes.find(p=>String(p.pid)===selected);
    const q=$("process-search").value.trim(), term=q.toLowerCase();
    const matches=info.processes.filter(p=>visible(p,q));
    const games=narakaMatches(), gameName=naraka.toLowerCase();
    const gameQuery=!!term && gameName.includes(term);
    const items=info.processes.filter(p=>visible(p,q) || (!autoSelect && String(p.pid)===selected));
    $("process").replaceChildren(opt("", "选择正在运行的应用"),
      opt(narakaOption,naraka+" · 预设"+(games.length===1?" · PID "+games[0].pid:"")),
      ...items.map(p=>opt(p.pid,label(p))));
    if(autoSelect && (term===gameName || term===gameName.slice(0,-4))){targetPreset=true;$("process").value=narakaOption;}
    else if(autoSelect && q && matches.length===1){targetPreset=false;$("process").value=String(matches[0].pid);}
    else if(targetPreset && (!q || gameQuery))$("process").value=narakaOption;
    else if (preferred && items.includes(preferred) && (q || !profile.path || samePath(preferred.path,profile.path))) $("process").value=selected;
    else if(!q && profile.path){
      const saved=items.filter(p=>samePath(p.path,profile.path));
      if(saved.length===1)$("process").value=String(saved[0].pid);
    }
    sync();
  }
  function targetProcess() {
    const value=$("process").value;
    if(value===narakaOption){
      const games=narakaMatches();
      return games.length===1?games[0]:null;
    }
    return info.processes.find(p=>String(p.pid)===value);
  }
  function draft() {
    const target=targetProcess();
    if(!target || !chosen.size || !$("first").value || (mode==="s2" && !$("second").value)) return null;
    return {pid:target.pid,identity:target.identity,mode,cores:[...chosen],first:Number($("first").value),second:mode==="s2"?Number($("second").value):-1,
      enforce:$("enforce").checked, firstHard:$("firstHard").checked,
      cpu:Number($("cpu").value),gpu:Number($("gpu").value),memory:Number($("memory").value),io:Number($("io").value)};
  }
  function sync() {
    const r=draft(), available=!!bridge;
    for(const b of document.querySelectorAll(".op")) b.disabled=busy || !available;
    for(const b of document.querySelectorAll("[data-preset]"))b.disabled=busy || !ready || info.groups!==1;
    $("apply").disabled=busy || !available || running || !r || info.groups!==1 || (isolation.isolation.length>0 && r.pid!==isolation.exempt);
    $("stop").disabled=busy || !available || !running;
    $("win-set").disabled=busy || !available;
    $("win-restore").disabled=busy || !available || !backup;
    $("access-state").textContent=available?(admin?"管理员模式":"普通模式"):"预览";
    $("elevate").hidden=admin || !available;
    $("timer-stop").disabled=busy || !available || !held;
    for(const button of document.querySelectorAll("#startup,#startup-update,[data-close]"))
      button.disabled=busy || !available || !settings;
    $("two-core").hidden=mode!=="s2";
    $("firstHard").disabled=mode==="s2";
    $("hard-desc").textContent=mode==="s2"?"S2 固定两条关键线程":"固定采样最活跃的关键线程";
    $("auto-bind").disabled=!ready || !available;
    const on=isolation.isolation.length>0, hold=on || busy, bad=reserved.size>=logicalCount();
    $("isolate").disabled=busy || !available || on || !reserved.size || bad || info.groups!==1;
    $("isolate-off").disabled=busy || !available || !on;
    $("iso-clear").disabled=hold || !reserved.size;
    $("iso-status").textContent=on?"隔离中":"未启用";
    for(const b of $("isolation-grid").querySelectorAll("button"))b.disabled=hold || info.groups!==1;
    const lp=on?isolation.isolation:[...reserved], selected=targetProcess();
    const usingPreset=$("process").value===narakaOption, games=usingPreset?narakaMatches():[];
    const targetNote=$("target-note");
    targetNote.hidden=!usingPreset || games.length===1;
    if(!targetNote.hidden)targetNote.textContent=games.length>1?"找到多个同名进程，请在列表中按 PID 选择。":"尚未找到游戏进程，请启动永劫无间后点「刷新进程」。";
    const exempt=on?isolation.exempt:(running?isolation.pid:(selected?selected.pid:0));
    const keep=info.processes.find(p=>p.pid===exempt);
    $("iso-count").textContent=lp.length?"已选 "+lp.length+" / "+logicalCount()+" 个逻辑线程":"尚未选择要隔离的 LP";
    $("iso-target").textContent=exempt?"保留目标："+(keep?label(keep):"PID "+exempt):"未指定保留目标，可先在调度页选进程。";
    $("iso-effect").textContent=on?"已调整 "+isolation.affected+" 个会话应用"+(isolation.skipped?" · 跳过 "+isolation.skipped+" 个不可调整进程":"")+"。":info.groups>1?"当前不支持跨处理器组隔离。":bad && lp.length?"至少留一个 LP 不隔离。":"隔离范围：当前桌面会话中可管理的应用。";
    $("profile-note").textContent=memoryError?"无法保存选项。":topologyChanged?"CPU 拓扑已变更，请确认核心选项后再应用。":
      autoPending?"正在等 "+(targetPreset?naraka:profile.name)+" 启动并自动绑定。":!usingPreset && !selected && profile.name?"已记住 "+profile.name+"，启动应用后可刷新进程。":"调度和隔离选项会自动记住。";
    if(!r) $("preview").textContent="选择运行中的进程和物理核心。S2 至少需要两个物理核。";
    else {
      const p=info.processes.find(item=>item.pid===r.pid);
      $("preview").textContent=p.name+" · "+mode.toUpperCase()+" · "+r.cores.length+" 核 · 首核 C"+r.first+
        (mode==="s2"?"/C"+r.second:"")+(r.enforce?" · 进程强绑":"")+
        (running?"。要应用新规则，请先还原当前规则。":on && r.pid!==isolation.exempt?"。请关闭隔离，再以这个进程重新应用隔离。":"。");
    }
  }
  function active(s) {
    const first=s.isolation.length>0 && !isolation.isolation.length;
    isolation=s;
    if(first){
      reserved=new Set(s.isolation);
      renderIsolation();
    }
    running=s.running;
    document.body.classList.toggle("active",running);
    $("activity").textContent=running?s.mode.toUpperCase()+" · PID "+s.pid:"未应用";
    if(s.noticeId!==noticeId){noticeId=s.noticeId;showResult(s.noticeOk,s.noticeMessage);}
    sync();
  }
  document.addEventListener("click",e=>{
    const b=e.target.closest("button");
    if(!b)return;
    if(b.dataset.view || b.dataset.jump) page(b.dataset.view || b.dataset.jump);
    if(b.dataset.preset)applyPreset(b.dataset.preset);
    if(b.dataset.mode) {
      setMode(b.dataset.mode);
      editProfile();
    }
    if(b.dataset.core!==undefined) {
      const n=Number(b.dataset.core);
      if(chosen.has(n))chosen.delete(n);else chosen.add(n);
      renderCores();
      editProfile();
      const fresh=$("core-grid").querySelector('[data-core="'+n+'"]');
      if(fresh)fresh.focus();
    }
    if(b.dataset.isolateLp!==undefined) {
      const n=Number(b.dataset.isolateLp);
      if(reserved.has(n))reserved.delete(n);else reserved.add(n);
      b.setAttribute("aria-pressed",String(reserved.has(n)));
      saveProfile();sync();
    }
  });
  $("fill-cores").onclick=()=>{chosen=chosen.size===info.cores.length?new Set():new Set(info.cores.map(c=>c.id));renderCores();editProfile();};
  $("first").onchange=()=>{updateSecond();editProfile();};
  $("process-search").oninput=()=>{processList(true);if(targetProcess() || $("process").value===narakaOption)editProfile();else{autoPending=false;clearTimeout(autoTimer);sync();}};
  $("process").onchange=()=>{
    targetPreset=$("process").value===narakaOption;
    if(!targetProcess() || targetPreset){profile.path="";profile.name="";}
    editProfile();
  };
  $("iso-clear").onclick=()=>{reserved.clear();saveProfile();renderIsolation();};
  $("isolate").onclick=()=>{
    const target=targetProcess();
    post("isolate",{logicalIds:[...reserved],target:running?isolation.pid:target?target.pid:0,identity:target?target.identity:""});
  };
  $("isolate-off").onclick=()=>post("isolateOff");
  for(const id of ["enforce","firstHard","second",...priorityFields])$(id).onchange=editProfile;
  $("refresh").onclick=()=>post("refresh",{report:true});
  $("apply").onclick=()=>{const r=draft();if(r){editProfile();post("apply",{rule:r});}};
  $("stop").onclick=()=>post("stop");
  $("startup").onchange=()=>post("startup",{value:$("startup").checked});
  $("auto-bind").onchange=editProfile;
  $("startup-update").onclick=()=>post("startup",{value:true});
  for(const button of document.querySelectorAll("[data-close]"))
    button.onclick=()=>{if(settings.closeBehavior!==button.dataset.close)post("closeBehavior",{value:button.dataset.close});};
  $("win-set").onclick=()=>post("winset",{value:Number($("win32").value)});
  $("win-restore").onclick=()=>post("winrestore");
  $("elevate").onclick=()=>{saveProfile();post("elevate",{profile});};
  $("timer-set").onclick=()=>{if($("timer").reportValidity())post("timer",{value:$("timer").valueAsNumber});};
  $("timer-stop").onclick=()=>post("timerOff");
  for(const button of document.querySelectorAll("[data-optimize]"))button.onclick=()=>{
    if(!admin){
      showOptimization(false,"请点窗口底部「以管理员重启」，授权后再执行。");
      return;
    }
    pendingOptimization=true;
    showOptimization(null,"正在应用并核对设置…");
    post(button.dataset.optimize);
  };
  sync();
  if(!bridge){$("notice").textContent="界面预览";return;}
  bridge.addEventListener("message",({data:d})=>{
    if(d.kind==="busy"){busy=d.on;sync();if(!busy){pendingOptimization=false;checkAutoBind();}}
    if(d.kind==="notice"){
      showResult(d.ok,d.message);
      if(pendingOptimization)showOptimization(d.ok,d.message);
    }
    if(d.kind==="optimizationResult")showOptimization(d.ok,d.message);
    if(d.kind==="optimizationState"){
      for(const button of document.querySelectorAll("[data-backup]"))button.hidden=!d.value[button.dataset.backup];
    }
    if(d.kind==="status")active(d.value);
    if(d.kind==="settings"){
      settings=d.value;
      $("startup").checked=settings.startup;
      $("startup-update").hidden=!settings.startup || settings.startupHere;
      $("startup-note").textContent=settings.startup && !settings.startupHere?"自启指向其他位置，可改用当前版本。":"登录 Windows 后自动打开工具箱。";
      for(const button of document.querySelectorAll("[data-close]"))
        button.setAttribute("aria-pressed",String(button.dataset.close===settings.closeBehavior));
      $("closing-note").textContent=settings.closeBehavior==="tray"?"关闭后继续运行；右键托盘图标可退出。":"退出时结束后台调度并释放计时器请求。";
      sync();
    }
    if(d.kind==="overview") {
      info=d.value;admin=d.admin;
      let imported=false;
      if(!populated && typeof d.importedProfile==="string")
        try { const draft=JSON.parse(d.importedProfile); if(draft && typeof draft==="object"){profile=draft;imported=true;} } catch (_) {}
      info.processes.sort((a,b)=>Number(!!b.title)-Number(!!a.title)||a.name.localeCompare(b.name,"zh-CN")||a.pid-b.pid);
      if(!populated && info.cores.length){chosen=new Set(info.cores.map(c=>c.id));populated=true;restoreProfile();if(imported)autoPending=false;}
      $("topology").textContent=info.cores.length+" / "+logicalCount();
      processList();renderCores();renderIsolation();active(info.status);
      if(imported)saveProfile();
    }
    if(d.kind==="system") {
      const s=d.value;
      backup=s.hasBackup;held=s.held>0;
      $("win-value").textContent=s.win32==null?"未配置":"当前 "+s.win32+"（0x"+Number(s.win32).toString(16).toUpperCase().padStart(2,"0")+"）";
      $("tick").textContent=s.timer?s.timer+" ms":"未读取";
      $("timer").min=s.min;$("timer").max=s.max;
      $("timer-range").textContent="支持 "+s.min+"–"+s.max+" ms"+(s.held?" · 本工具请求 "+s.held+" ms":"");
      sync();
    }
  });
  post("refresh");
})();
