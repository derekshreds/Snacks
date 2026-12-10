// Now Playing's visuals (WebGL 2): Fluid, Cover dust, Silk and Ambient cover, under the controls, moving with the music
// and coloured from the album cover. Each style renders in HDR, then bloom, filmic tone mapping, lens fringing, vignette
// and grain. The music's own analyser feeds it (music/player.js musicAnalyser), its decibel range shifted by the volume
// so the picture moves alike at any volume (each element applies its volume before the analyser hears it).
//
//   const visuals = mountVisuals(canvas, { style: 'fluid', analyser: () => node, levelDb: () => dB, cover: imageOrCanvas });
//   visuals.setStyle('silk') · visuals.setCover(image) · visuals.stop()
// Throws when WebGL 2 or float render targets (EXT_color_buffer_float) are missing: the caller keeps its blurred cover.

/** The styles the engine draws, by id. */
export const VISUAL_ENGINE_STYLES = ['fluid', 'dust', 'silk', 'ambient'];

export function mountVisuals(cv, opts = {}) {
opts = { underUi: true, ...opts };
const STYLES=[
 {id:'fluid',name:'Fluid',desc:'Ink in water; every kick splashes the album colours'},
 {id:'dust',name:'Cover dust',desc:'The cover as 262,000 lights, blown apart by the beat'},
 {id:'silk',name:'Silk',desc:'A lit, iridescent surface shaped by the song'},
 {id:'ambient',name:'Ambient cover',desc:'The cover, blurred and rippling'},
];
const gl=cv.getContext('webgl2',{antialias:false,alpha:false,depth:false,premultipliedAlpha:false,powerPreference:'high-performance'});
if(!gl)throw new Error('WebGL 2 is not available');
if(!gl.getExtension('EXT_color_buffer_float'))throw new Error('EXT_color_buffer_float is not available');
gl.pixelStorei(gl.UNPACK_ALIGNMENT,1);
// ---------- GL helpers ----------
function compile(type,src){const s=gl.createShader(type);gl.shaderSource(s,src);gl.compileShader(s);
 if(!gl.getShaderParameter(s,gl.COMPILE_STATUS))throw new Error(gl.getShaderInfoLog(s)+'\n'+src.split('\n').slice(0,4).join(' '));return s;}
function prog(vs,fs,tf){const p=gl.createProgram();gl.attachShader(p,compile(gl.VERTEX_SHADER,vs));gl.attachShader(p,compile(gl.FRAGMENT_SHADER,fs));
 if(tf)gl.transformFeedbackVaryings(p,tf,gl.SEPARATE_ATTRIBS);gl.linkProgram(p);if(!gl.getProgramParameter(p,gl.LINK_STATUS))throw new Error(gl.getProgramInfoLog(p));
 const locs=new Map();return{p,loc:n=>{if(!locs.has(n))locs.set(n,gl.getUniformLocation(p,n));return locs.get(n);}};}
function use(pr,vals){gl.useProgram(pr.p);let unit=0;for(const k in vals){const l=pr.loc(k);if(l===null)continue;const v=vals[k];
 if(v instanceof WebGLTexture){gl.activeTexture(gl.TEXTURE0+unit);gl.bindTexture(gl.TEXTURE_2D,v);gl.uniform1i(l,unit++);}
 else if(typeof v==='number')gl.uniform1f(l,v);else if(v.length===2)gl.uniform2fv(l,v);else if(v.length===3)gl.uniform3fv(l,v);else if(v.length===16)gl.uniformMatrix4fv(l,false,v);else if(v.length===24)gl.uniform4fv(l,v);}}
function target(w,h,depth){const t=gl.createTexture();gl.bindTexture(gl.TEXTURE_2D,t);gl.texImage2D(gl.TEXTURE_2D,0,gl.RGBA16F,w,h,0,gl.RGBA,gl.HALF_FLOAT,null);
 for(const [k,v] of [[gl.TEXTURE_MIN_FILTER,gl.LINEAR],[gl.TEXTURE_MAG_FILTER,gl.LINEAR],[gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE],[gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE]])gl.texParameteri(gl.TEXTURE_2D,k,v);
 const f=gl.createFramebuffer();gl.bindFramebuffer(gl.FRAMEBUFFER,f);gl.framebufferTexture2D(gl.FRAMEBUFFER,gl.COLOR_ATTACHMENT0,gl.TEXTURE_2D,t,0);let rb=null;
 if(depth){rb=gl.createRenderbuffer();gl.bindRenderbuffer(gl.RENDERBUFFER,rb);gl.renderbufferStorage(gl.RENDERBUFFER,gl.DEPTH_COMPONENT24,w,h);gl.framebufferRenderbuffer(gl.FRAMEBUFFER,gl.DEPTH_ATTACHMENT,gl.RENDERBUFFER,rb);}
 gl.clearColor(0,0,0,1);gl.clear(gl.COLOR_BUFFER_BIT);return{t,f,w,h,free(){gl.deleteTexture(t);gl.deleteFramebuffer(f);if(rb)gl.deleteRenderbuffer(rb);}};}
function twin(w,h){let a=target(w,h),b=target(w,h);return{get read(){return a},get write(){return b},swap(){[a,b]=[b,a]},w,h,free(){a.free();b.free();}};}
const quad=gl.createVertexArray();gl.bindVertexArray(quad);const qb=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,qb);
gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,3,-1,-1,3]),gl.STATIC_DRAW);gl.enableVertexAttribArray(0);gl.vertexAttribPointer(0,2,gl.FLOAT,false,0,0);
function draw(tg){gl.bindFramebuffer(gl.FRAMEBUFFER,tg?tg.f:null);gl.viewport(0,0,tg?tg.w:cv.width,tg?tg.h:cv.height);gl.bindVertexArray(quad);gl.drawArrays(gl.TRIANGLES,0,3);}
// ---------- Shaders ----------
const V2=`#version 300 es
layout(location=0) in vec2 a;uniform vec2 texel;out vec2 vUv,vL,vR,vT,vB;
void main(){vUv=a*.5+.5;vL=vUv-vec2(texel.x,0.);vR=vUv+vec2(texel.x,0.);vT=vUv+vec2(0.,texel.y);vB=vUv-vec2(0.,texel.y);gl_Position=vec4(a,0.,1.);}`;
const F2=`#version 300 es
precision highp float;precision highp sampler2D;in vec2 vUv,vL,vR,vT,vB;out vec4 o;
uniform vec3 uP0,uP1,uP2,uP3;uniform float uTime,uBass,uMid,uHigh,uBeat,uBeatAge;uniform vec2 uRes;
vec3 pal(float t){t=fract(t)*4.;vec3 c=mix(uP0,uP1,smoothstep(0.,1.,t));c=mix(c,uP2,smoothstep(1.,2.,t));c=mix(c,uP3,smoothstep(2.,3.,t));return mix(c,uP0,smoothstep(3.,4.,t));}
`;
const SRC={
splats:`uniform sampler2D uTarget;uniform float aspect,count;uniform vec4 uPts[6],uCols[6];
void main(){vec3 c=texture(uTarget,vUv).xyz;for(int i=0;i<6;i++){if(float(i)>=count)break;vec2 p=vUv-uPts[i].xy;p.x*=aspect;c+=exp(-dot(p,p)/uPts[i].z)*uCols[i].rgb;}o=vec4(c,1.);}`,
advect:`uniform sampler2D uVelocity,uSource;uniform float dt,dissipation;uniform vec2 simTexel;
void main(){vec2 c=vUv-dt*texture(uVelocity,vUv).xy*simTexel;o=vec4(texture(uSource,c).rgb/(1.+dissipation*dt),1.);}`,
divergence:`uniform sampler2D uVelocity;
void main(){float L=texture(uVelocity,vL).x,R=texture(uVelocity,vR).x,T=texture(uVelocity,vT).y,B=texture(uVelocity,vB).y;vec2 C=texture(uVelocity,vUv).xy;
 if(vL.x<0.)L=-C.x;if(vR.x>1.)R=-C.x;if(vT.y>1.)T=-C.y;if(vB.y<0.)B=-C.y;o=vec4(.5*(R-L+T-B),0.,0.,1.);}`,
vorticity:`uniform sampler2D uVelocity;uniform float curl,dt;uniform vec2 texel;
float cu(vec2 u){return .5*(texture(uVelocity,u+vec2(texel.x,0.)).y-texture(uVelocity,u-vec2(texel.x,0.)).y-texture(uVelocity,u+vec2(0.,texel.y)).x+texture(uVelocity,u-vec2(0.,texel.y)).x);}
void main(){float L=cu(vL),R=cu(vR),T=cu(vT),B=cu(vB),C=cu(vUv);
 vec2 f=.5*vec2(abs(T)-abs(B),abs(R)-abs(L));f/=length(f)+1e-4;f*=curl*C;f.y*=-1.;vec2 v=texture(uVelocity,vUv).xy+f*dt;o=vec4(clamp(v,-1000.,1000.),0.,1.);}`,
pressure:`uniform sampler2D uPressure,uDivergence;uniform float scale;
void main(){float L=texture(uPressure,vL).x,R=texture(uPressure,vR).x,T=texture(uPressure,vT).x,B=texture(uPressure,vB).x;o=vec4((scale*(L+R+B+T)-texture(uDivergence,vUv).x)*.25,0.,0.,1.);}`,
gradient:`uniform sampler2D uPressure,uVelocity;
void main(){float L=texture(uPressure,vL).x,R=texture(uPressure,vR).x,T=texture(uPressure,vT).x,B=texture(uPressure,vB).x;o=vec4(texture(uVelocity,vUv).xy-vec2(R-L,T-B),0.,1.);}`,
fluidShow:`uniform sampler2D uDye;
void main(){vec3 c=texture(uDye,vUv).rgb;float l=length(texture(uDye,vL).rgb),r=length(texture(uDye,vR).rgb),t=length(texture(uDye,vT).rgb),b=length(texture(uDye,vB).rgb);
 vec3 n=normalize(vec3(l-r,b-t,.6));float lit=.75+.45*max(dot(n,normalize(vec3(-.4,.5,1.))),0.);float spec=pow(max(dot(n,normalize(vec3(-.25,.35,1.))),0.),24.);
 vec3 bg=mix(uP0,uP1,.3)*.015*(1.-.6*length(vUv-.5));o=vec4(bg+c*lit+spec*length(c)*.35,1.);}`,
sky:`void main(){vec2 p=vUv-.5;vec3 c=mix(uP0,uP1,smoothstep(1.,-.1,vUv.y)*.6)*.05;c+=uP2*exp(-length(p*vec2(1.,2.4)-vec2(0.,.04))*5.)*(.05+uBass*.12);o=vec4(c,1.);}`,
liquid:`uniform sampler2D uCover;uniform float uAmbient;
float spec(float x){return 0.;}
void main(){vec2 uv=(gl_FragCoord.xy-.5*uRes)/uRes.y;float r=length(uv),ang=atan(uv.y,uv.x);
 vec2 bu=uv*.42+.5+vec2(sin(uTime*.07),cos(uTime*.05))*.04;vec3 bg=textureLod(uCover,bu,6.).rgb*.35;
 float rip=sin(r*34.-uTime*6.)*exp(-r*2.2)*(.003+.016*uBass)+sin(r*60.-uBeatAge*40.)*exp(-abs(r-uBeatAge*.8)*12.)*.012*max(0.,1.-uBeatAge);
 vec2 d=uv/max(r,1e-3)*rip*(1.+uAmbient*1.5);float size=mix(.33,1.05,uAmbient)*(1.+.05*uBeat+.035*uBass);float rot=sin(uTime*.2)*.04;
 vec2 p=mat2(cos(rot),-sin(rot),sin(rot),cos(rot))*(uv+d);vec2 cu=p/(2.*size)+.5;float ca=.004+.02*uHigh;
 float lod=uAmbient*3.;vec3 c=vec3(textureLod(uCover,cu+d*ca*40.,lod).r,textureLod(uCover,cu,lod).g,textureLod(uCover,cu-d*ca*40.,lod).b)*mix(1.,.55,uAmbient);
 vec2 qd=abs(p)-vec2(size-.035);float rr=length(max(qd,0.))+min(max(qd.x,qd.y),0.)-.035;float m=1.-smoothstep(0.,.003,rr);
 float glow=exp(-max(rr,0.)*16.)*(.22+uBass*.9+uBeat*.6);float shade=1.-.2*smoothstep(0.,.4,length(p+vec2(.2,-.2)));
 o=vec4(mix(bg*(1.-.7*exp(-max(rr,0.)*5.)),c*shade*(1.+.6*uBeat),m)+pal(ang/6.2831+uTime*.03)*glow*(1.-m)*1.4*(1.-uAmbient),1.);}`,
down:`uniform sampler2D uSrc;uniform vec2 srcTexel;uniform float prefilter,threshold;
vec3 s(vec2 o2){return texture(uSrc,vUv+o2*srcTexel).rgb;}
void main(){vec3 c=s(vec2(0))*.125+(s(vec2(-2,2))+s(vec2(2,2))+s(vec2(-2,-2))+s(vec2(2,-2)))*.03125+(s(vec2(0,2))+s(vec2(-2,0))+s(vec2(2,0))+s(vec2(0,-2)))*.0625
 +(s(vec2(-1,1))+s(vec2(1,1))+s(vec2(-1,-1))+s(vec2(1,-1)))*.125;
 if(prefilter>.5){float br=max(c.r,max(c.g,c.b));float soft=clamp(br-threshold+.4,0.,.8);soft=soft*soft/1.6;c*=max(soft,br-threshold)/max(br,1e-4);}
 o=vec4(min(c,vec3(60.)),1.);}`,
up:`uniform sampler2D uSrc;uniform vec2 srcTexel;
void main(){vec2 d=srcTexel;vec3 c=texture(uSrc,vUv+vec2(-d.x,d.y)).rgb+2.*texture(uSrc,vUv+vec2(0.,d.y)).rgb+texture(uSrc,vUv+d).rgb+2.*texture(uSrc,vUv+vec2(-d.x,0.)).rgb
 +4.*texture(uSrc,vUv).rgb+2.*texture(uSrc,vUv+vec2(d.x,0.)).rgb+texture(uSrc,vUv-d).rgb+2.*texture(uSrc,vUv+vec2(0.,-d.y)).rgb+texture(uSrc,vUv+vec2(d.x,-d.y)).rgb;o=vec4(c/16.,1.);}`,
composite:`uniform sampler2D uHdr,uBloom;uniform float bloom,exposure;
vec3 aces(vec3 x){return clamp((x*(2.51*x+.03))/(x*(2.43*x+.59)+.14),0.,1.);}
void main(){vec2 dc=vUv-.5;float ca=.006*dot(dc,dc);vec3 h=vec3(texture(uHdr,vUv-dc*ca).r,texture(uHdr,vUv).g,texture(uHdr,vUv+dc*ca).b);
 vec3 c=aces((h+texture(uBloom,vUv).rgb*bloom)*exposure);c*=1.-.32*pow(length(dc)*1.3,2.4);c=pow(c,vec3(1./2.2));
 float g=fract(sin(dot(gl_FragCoord.xy+fract(uTime*7.)*97.,vec2(12.9898,78.233)))*43758.5453);o=vec4(c+(g-.5)*.03,1.);}`,
};
const P={};
const DUST_UPDATE=`#version 300 es
precision highp float;layout(location=0) in vec3 aPos;layout(location=1) in vec3 aVel;out vec3 oPos;out vec3 oVel;
uniform float uTime,uDt,uBass,uMid,uKick,uSide;uniform sampler2D uSpec;
vec3 flow(vec3 p,float t){return vec3(2.7*cos(2.7*p.y+.3*t)-1.9*cos(1.9*p.z+1.1*t),2.3*cos(2.3*p.z-.7*t)-1.5*cos(1.5*p.x-.8*t),2.1*cos(2.1*p.x+.5*t)-1.7*cos(1.7*p.y+t));}
float h1(float n){return fract(sin(n)*43758.5453);}
void main(){int side=int(uSide),id=gl_VertexID;vec2 ij=vec2(float(id%side),float(id/side))/(uSide-1.);vec3 home=vec3((ij-.5)*2.,0.);
 float sp=texture(uSpec,vec2(.04+abs(ij.x-.5)*1.1,.5)).r;home.z+=pow(sp,2.2)*.5*(1.-abs(ij.y-.5)*1.4);
 vec3 p=aPos,v=aVel;float loose=clamp(uBass*.9+uMid*.4,0.,1.);
 v+=(home-p)*(7.-4.5*loose)*uDt;v+=(flow(p*1.4+vec3(0.,0.,uTime*.15),uTime*.6)+flow(p*3.1,uTime*.9)*.4)*(.12+loose*1.4)*uDt;
 float h=h1(float(id)*.1234);vec3 dir=normalize(vec3(p.xy+vec2(h-.5,h1(h*91.7)-.5)*.7,.9+h));v+=dir*uKick*(1.2+3.5*h*h);
 v*=exp(-uDt*3.);oPos=p+v*uDt;oVel=v;}`;
const DUST_DRAW_V=`#version 300 es
precision highp float;layout(location=0) in vec3 aPos;uniform mat4 uPV;uniform float uSide,uSize;uniform sampler2D uCover;out vec3 vCol;out float vAway;
void main(){int side=int(uSide),id=gl_VertexID;vec2 ij=vec2(float(id%side),float(id/side))/(uSide-1.);vec3 home=vec3((ij-.5)*2.,0.);
 vCol=textureLod(uCover,ij,0.).rgb;vAway=clamp(length(aPos.xy-home.xy)*2.+abs(aPos.z)*.6,0.,1.);vec4 c=uPV*vec4(aPos,1.);gl_Position=c;gl_PointSize=max(1.,uSize/c.w*(1.+vAway*.6));}`;
const DUST_DRAW_F=`#version 300 es
precision highp float;in vec3 vCol;in float vAway;uniform float uGain;out vec4 o;
void main(){vec2 d=gl_PointCoord-.5;float r=dot(d,d);if(r>.25)discard;o=vec4(vCol*smoothstep(.25,0.,r)*uGain*(1.+vAway*3.),1.);}`;
const SILK_V=`#version 300 es
precision highp float;layout(location=0) in vec2 aUV;uniform mat4 uPV;uniform sampler2D uHist;uniform float uHead,uTime,uBass;out vec3 vPos,vN;out float vH,vD;
float H(vec2 uv){float x=uv.x*2.-1.;float row=(mod(uHead-uv.y*63.+128.,64.)+.5)/64.;float s=texture(uHist,vec2(.05+abs(x)*.5,row)).r;
 return pow(s,1.8)*.62*exp(-x*x*2.)+.06*sin(x*5.+uv.y*8.-uTime*.7)*(.5+uBass)+.025*sin(x*12.-uTime*1.2+uv.y*19.);}
void main(){vec2 uv=aUV;float h=H(uv),e=1./220.,f=1./130.;float hu=(H(uv+vec2(e,0.))-H(uv-vec2(e,0.)))/(2.*e),hv=(H(uv+vec2(0.,f))-H(uv-vec2(0.,f)))/(2.*f);
 vN=normalize(vec3(-7.*hu,44.8,6.4*hv));vec3 p=vec3((uv.x*2.-1.)*3.2,h,-uv.y*7.);vPos=p;vH=h;vD=uv.y;gl_Position=uPV*vec4(p,1.);}`;
const SILK_F=`#version 300 es
precision highp float;in vec3 vPos,vN;in float vH,vD;out vec4 o;uniform vec3 uEye,uP0,uP1,uP2,uP3;uniform float uTime,uBeat;
vec3 pal(float t){t=fract(t)*4.;vec3 c=mix(uP0,uP1,smoothstep(0.,1.,t));c=mix(c,uP2,smoothstep(1.,2.,t));c=mix(c,uP3,smoothstep(2.,3.,t));return mix(c,uP0,smoothstep(3.,4.,t));}
void main(){vec3 n=normalize(vN);if(!gl_FrontFacing)n=-n;vec3 v=normalize(uEye-vPos);vec3 l1=normalize(vec3(-.5,.7,-.8)),l2=normalize(vec3(.7,.3,.5));
 float nv=max(dot(n,v),0.),fres=pow(1.-nv,5.);float s1=pow(max(dot(n,normalize(l1+v)),0.),120.),s2=pow(max(dot(n,normalize(l2+v)),0.),36.);
 vec3 irid=pal(nv*1.3+vH*1.2+vD*.4+uTime*.02);vec3 c=pal(.1+vD*.3)*.025*(.3+max(dot(n,l1),0.))+irid*fres*.9+mix(vec3(1.),pal(.6),.5)*s1*4.+pal(.85)*s2*.7;
 c+=irid*pow(clamp(vH*1.9,0.,1.),3.)*(.9+uBeat*1.2);o=vec4(c*exp(-vD*2.3),1.);}`;
try{for(const k in SRC)P[k]=prog(V2,F2+SRC[k]);P.dustUpdate=prog(DUST_UPDATE,`#version 300 es
precision highp float;out vec4 o;void main(){o=vec4(0.);}`,['oPos','oVel']);P.dustDraw=prog(DUST_DRAW_V,DUST_DRAW_F);P.silk=prog(SILK_V,SILK_F);}
catch(e){throw new Error('Shader: '+e.message);}
// ---------- Audio textures and cover ----------
function rTex(w,h){const t=gl.createTexture();gl.bindTexture(gl.TEXTURE_2D,t);gl.texImage2D(gl.TEXTURE_2D,0,gl.R8,w,h,0,gl.RED,gl.UNSIGNED_BYTE,new Uint8Array(w*h));
 gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);
 gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.REPEAT);return t;}
const NB=256,HR=64,specData=new Uint8Array(NB),specTex=rTex(NB,1),histTex=rTex(NB,HR);
const coverTex=gl.createTexture();let pal=[[.02,.03,.2],[.4,.03,.3],[1,.25,.08],[.05,.6,.8]];const lin=v=>Math.pow(v,2.2);
function setCover(img){const c=document.createElement('canvas');c.width=c.height=512;const x=c.getContext('2d');const s=Math.min(img.width,img.height);
 x.drawImage(img,(img.width-s)/2,(img.height-s)/2,s,s,0,0,512,512);gl.bindTexture(gl.TEXTURE_2D,coverTex);gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL,true);
 gl.texImage2D(gl.TEXTURE_2D,0,gl.SRGB8_ALPHA8,gl.RGBA,gl.UNSIGNED_BYTE,c);gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL,false);gl.generateMipmap(gl.TEXTURE_2D);
 gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR_MIPMAP_LINEAR);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);
 pal=palette(x).map(c3=>c3.map(lin));}
function palette(x){const d=x.getImageData(0,0,512,512).data,px=[];for(let i=0;i<d.length;i+=4*97){const r=d[i]/255,g=d[i+1]/255,b=d[i+2]/255,mx=Math.max(r,g,b),mn=Math.min(r,g,b);px.push([r,g,b,(mx-mn)+.05]);}
 let cs=[0,.25,.5,.75].map(f=>px[Math.floor(f*(px.length-1))].slice(0,3));
 for(let it=0;it<8;it++){const acc=cs.map(()=>[0,0,0,0]);for(const p of px){let bi=0,bd=9;cs.forEach((c,i)=>{const dd=(c[0]-p[0])**2+(c[1]-p[1])**2+(c[2]-p[2])**2;if(dd<bd){bd=dd;bi=i;}});
  const a=acc[bi];a[0]+=p[0]*p[3];a[1]+=p[1]*p[3];a[2]+=p[2]*p[3];a[3]+=p[3];}cs=acc.map((a,i)=>a[3]?[a[0]/a[3],a[1]/a[3],a[2]/a[3]]:cs[i]);}
 return cs.map(c=>{const m=Math.max(...c,.001),k=Math.min(1.4,.95/m);return c.map(v=>Math.min(1,v*k));}).sort((a,b)=>(a[0]+a[1]+a[2])-(b[0]+b[1]+b[2]));}

gl.bindTexture(gl.TEXTURE_2D,coverTex);gl.texImage2D(gl.TEXTURE_2D,0,gl.SRGB8_ALPHA8,1,1,0,gl.RGBA,gl.UNSIGNED_BYTE,new Uint8Array([20,20,28,255]));
gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
// ---------- Analysis ----------
let fbuf=new Uint8Array(1024),bass=0,mid=0,high=0,beat=0,beatAge=9,kick=0,avg=.2,lastBeat=0,head=0,lastHist=0;
function band(a,b){let s=0;for(let i=a;i<b;i++)s+=fbuf[i];return s/((b-a)*255);}
function analyse(dt,now){kick=0;const a=opts.analyser?.();
 if(a){if(fbuf.length!==a.frequencyBinCount)fbuf=new Uint8Array(a.frequencyBinCount);const db=Math.max(-50,Math.min(0,opts.levelDb?.()??0));
  a.minDecibels=-100+db;a.maxDecibels=-30+db;a.getByteFrequencyData(fbuf);}else fbuf.fill(0);
 const n=fbuf.length,lo=1,hi=n*.8,fp=i=>lo*Math.pow(hi/lo,i/(NB-1));
 for(let i=0;i<NB;i++){const a=fp(i),b=fp(i+1);let m;if(b-a<1){const k=Math.floor(a),f=a-k;m=fbuf[k]*(1-f)+fbuf[Math.min(n-1,k+1)]*f;}else{m=0;for(let k=Math.floor(a);k<Math.ceil(b)&&k<n;k++)m=Math.max(m,fbuf[k]);}specData[i]=m;}
 const b=band(1,8),m=band(8,90),h=band(90,420),k=1-Math.exp(-dt*12);bass+=(b-bass)*k;mid+=(m-mid)*k;high+=(h-high)*k;avg+=(b-avg)*(1-Math.exp(-dt*1.5));
 if(b>avg*1.28&&b>.35&&now-lastBeat>.28){lastBeat=now;beat=1;beatAge=0;kick=.6+b;}beat*=Math.exp(-dt*7);beatAge+=dt;
 gl.bindTexture(gl.TEXTURE_2D,specTex);gl.texSubImage2D(gl.TEXTURE_2D,0,0,0,NB,1,gl.RED,gl.UNSIGNED_BYTE,specData);
 if(now-lastHist>1/30){lastHist=now;head=(head+1)%HR;gl.bindTexture(gl.TEXTURE_2D,histTex);gl.texSubImage2D(gl.TEXTURE_2D,0,0,head,NB,1,gl.RED,gl.UNSIGNED_BYTE,specData);}}
// ---------- Matrices ----------
const sub=(a,b)=>[a[0]-b[0],a[1]-b[1],a[2]-b[2]],dot=(a,b)=>a[0]*b[0]+a[1]*b[1]+a[2]*b[2],cross=(a,b)=>[a[1]*b[2]-a[2]*b[1],a[2]*b[0]-a[0]*b[2],a[0]*b[1]-a[1]*b[0]],norm=a=>{const l=Math.hypot(...a);return a.map(v=>v/l);};
function persp(fy,as,n,f){const t=1/Math.tan(fy/2),nf=1/(n-f);return[t/as,0,0,0,0,t,0,0,0,0,(f+n)*nf,-1,0,0,2*f*n*nf,0];}
function look(e,c,u){const z=norm(sub(e,c)),x=norm(cross(u,z)),y=cross(z,x);return[x[0],y[0],z[0],0,x[1],y[1],z[1],0,x[2],y[2],z[2],0,-dot(x,e),-dot(y,e),-dot(z,e),1];}
function mul(a,b){const o=new Array(16);for(let i=0;i<4;i++)for(let j=0;j<4;j++){let s=0;for(let k=0;k<4;k++)s+=a[k*4+j]*b[i*4+k];o[i*4+j]=s;}return o;}
// ---------- Frame targets ----------
let HDR=null,MIPS=[],W=0,H=0;
function ensureTargets(w,h){if(w===W&&h===H&&HDR)return;W=w;H=h;if(HDR)HDR.free();MIPS.forEach(m=>m.free());HDR=target(w,h,true);MIPS=[];let mw=w>>1,mh=h>>1;
 while(mw>=8&&mh>=8&&MIPS.length<7){MIPS.push(target(mw,mh));mw>>=1;mh>>=1;}FL.ready=false;}
function bloomPass(threshold){let s=HDR;MIPS.forEach((m,i)=>{use(P.down,{uSrc:s.t,srcTexel:[1/s.w,1/s.h],prefilter:i?0:1,threshold});draw(m);s=m;});
 gl.enable(gl.BLEND);gl.blendFunc(gl.ONE,gl.ONE);for(let i=MIPS.length-1;i>0;i--){use(P.up,{uSrc:MIPS[i].t,srcTexel:[1/MIPS[i].w,1/MIPS[i].h]});draw(MIPS[i-1]);}gl.disable(gl.BLEND);}
const common=t=>({uTime:t,uBass:bass,uMid:mid,uHigh:high,uBeat:beat,uBeatAge:beatAge,uRes:[W,H],uP0:pal[0],uP1:pal[1],uP2:pal[2],uP3:pal[3]});
// ---------- Fluid ----------
const FL={ready:false};
function fluidInit(){['vel','dye','prs'].forEach(k=>FL[k]&&FL[k].free());FL.div&&FL.div.free();
 const as=W/H,sh=128,sw=Math.round(sh*as),dh=Math.min(1024,H),dw=Math.round(dh*as);FL.vel=twin(sw,sh);FL.prs=twin(sw,sh);FL.dye=twin(dw,dh);FL.div=target(sw,sh);
 FL.as=as;FL.ready=true;FL.ang=0;}
// A frame's splats (at most 6) go into the velocity and the dye in one pass each: the same sums as a pass per splat.
const SPL={n:0,vp:new Float32Array(24),vc:new Float32Array(24),dp:new Float32Array(24),dc:new Float32Array(24)};
function fsplat(x,y,dx,dy,col,rad){const i=SPL.n++;if(i>=6)return;SPL.vp.set([x,y,rad,0],i*4);SPL.vc.set([dx,dy,0,0],i*4);
 SPL.dp.set([x,y,rad*1.2,0],i*4);SPL.dc.set([col[0],col[1],col[2],0],i*4);}
function flushSplats(){const n=Math.min(SPL.n,6);SPL.n=0;if(!n)return;
 use(P.splats,{uTarget:FL.vel.read.t,aspect:FL.as,count:n,uPts:SPL.vp,uCols:SPL.vc});draw(FL.vel.write);FL.vel.swap();
 use(P.splats,{uTarget:FL.dye.read.t,aspect:FL.as,count:n,uPts:SPL.dp,uCols:SPL.dc});draw(FL.dye.write);FL.dye.swap();}
function fluidFrame(dt,t){if(!FL.ready)fluidInit();const v=FL.vel,tx=[1/v.w,1/v.h];dt=Math.min(dt,1/30);
 FL.ang+=dt*(.5+mid*2.2);const r=.2+bass*.12;for(let i=0;i<2;i++){const a=FL.ang+i*Math.PI,x=.5+Math.cos(a)*r/FL.as,y=.5+Math.sin(a)*r,f=500+2200*mid;
  const c=pal[(i*2+Math.floor(t*.15))%4];fsplat(x,y,-Math.sin(a)*f,Math.cos(a)*f,c.map(q=>q*(.03+.32*(bass+mid))),.0009);}
 if(kick>0)for(let i=0;i<3;i++){const a=Math.random()*6.283,x=.5+Math.cos(a)*.08/FL.as,y=.5+Math.sin(a)*.08,f=3200+3200*kick;const c=pal[1+Math.floor(Math.random()*3)];
  fsplat(x,y,Math.cos(a)*f,Math.sin(a)*f,c.map(q=>q*(1.4+kick)),.0028);}
 if(high>.22&&Math.random()<high*.6){const x=Math.random(),y=Math.random();fsplat(x,y,(Math.random()-.5)*800,(Math.random()-.5)*800,pal[3].map(q=>q*.6),.0003);}
 flushSplats();
 // Curl inside the vorticity pass; the pressure's decay (x .8) inside the solver's first iteration.
 use(P.vorticity,{texel:tx,uVelocity:v.read.t,curl:26,dt});draw(v.write);v.swap();
 use(P.divergence,{texel:tx,uVelocity:v.read.t});draw(FL.div);
 for(let i=0;i<20;i++){use(P.pressure,{texel:tx,uPressure:FL.prs.read.t,uDivergence:FL.div.t,scale:i?1:.8});draw(FL.prs.write);FL.prs.swap();}
 use(P.gradient,{texel:tx,uPressure:FL.prs.read.t,uVelocity:v.read.t});draw(v.write);v.swap();
 use(P.advect,{texel:tx,simTexel:tx,uVelocity:v.read.t,uSource:v.read.t,dt,dissipation:.15});draw(v.write);v.swap();
 use(P.advect,{texel:[1/FL.dye.w,1/FL.dye.h],simTexel:tx,uVelocity:v.read.t,uSource:FL.dye.read.t,dt,dissipation:.9});draw(FL.dye.write);FL.dye.swap();
 use(P.fluidShow,{...common(t),texel:[1/FL.dye.w,1/FL.dye.h],uDye:FL.dye.read.t});draw(HDR);return{exposure:1.,bloom:.55,threshold:.7};}
// ---------- Cover dust ----------
const DU={};
function dustInit(side){const n=side*side,pos=new Float32Array(n*3),vel=new Float32Array(n*3);
 for(let i=0;i<n;i++){pos[i*3]=((i%side)/(side-1)-.5)*2;pos[i*3+1]=(Math.floor(i/side)/(side-1)-.5)*2;pos[i*3+2]=(Math.random()-.5)*4;}
 const sets=[0,1].map(()=>{const p=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,p);gl.bufferData(gl.ARRAY_BUFFER,pos,gl.DYNAMIC_COPY);
  const v=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,v);gl.bufferData(gl.ARRAY_BUFFER,vel,gl.DYNAMIC_COPY);
  const vao=gl.createVertexArray();gl.bindVertexArray(vao);gl.bindBuffer(gl.ARRAY_BUFFER,p);gl.enableVertexAttribArray(0);gl.vertexAttribPointer(0,3,gl.FLOAT,false,0,0);
  gl.bindBuffer(gl.ARRAY_BUFFER,v);gl.enableVertexAttribArray(1);gl.vertexAttribPointer(1,3,gl.FLOAT,false,0,0);gl.bindVertexArray(null);
  const tf=gl.createTransformFeedback();gl.bindTransformFeedback(gl.TRANSFORM_FEEDBACK,tf);gl.bindBufferBase(gl.TRANSFORM_FEEDBACK_BUFFER,0,p);gl.bindBufferBase(gl.TRANSFORM_FEEDBACK_BUFFER,1,v);
  gl.bindTransformFeedback(gl.TRANSFORM_FEEDBACK,null);return{vao,tf};});gl.bindBuffer(gl.ARRAY_BUFFER,null);Object.assign(DU,{side,n,sets,cur:0,ready:true});}
function dustFrame(dt,t){if(!DU.ready)dustInit(512);dt=Math.min(dt,1/30);const a=DU.sets[DU.cur],b=DU.sets[1-DU.cur];
 use(P.dustUpdate,{uTime:t,uDt:dt,uBass:bass,uMid:mid,uKick:kick,uSide:DU.side,uSpec:specTex});gl.enable(gl.RASTERIZER_DISCARD);gl.bindVertexArray(a.vao);
 gl.bindTransformFeedback(gl.TRANSFORM_FEEDBACK,b.tf);gl.beginTransformFeedback(gl.POINTS);gl.drawArrays(gl.POINTS,0,DU.n);gl.endTransformFeedback();
 gl.bindTransformFeedback(gl.TRANSFORM_FEEDBACK,null);gl.disable(gl.RASTERIZER_DISCARD);DU.cur=1-DU.cur;
 use(P.sky,{...common(t)});draw(HDR);
 const eye=[Math.sin(t*.13)*.9,.25+Math.sin(t*.09)*.25,(opts.underUi?3.4:2.75)+Math.sin(t*.07)*.2],PV=mul(persp(.8,W/H,.05,40),look(eye,[0,0,0],[0,1,0]));
 gl.bindFramebuffer(gl.FRAMEBUFFER,HDR.f);gl.viewport(0,0,W,H);gl.enable(gl.BLEND);gl.blendFunc(gl.ONE,gl.ONE);
 use(P.dustDraw,{uPV:PV,uSide:DU.side,uSize:7.2*H/1080,uCover:coverTex,uGain:opts.underUi?.14:.26});gl.bindVertexArray(b.vao);gl.drawArrays(gl.POINTS,0,DU.n);gl.disable(gl.BLEND);gl.bindVertexArray(null);
 return{exposure:1.05,bloom:.7,threshold:.85};}
// ---------- Silk ----------
const SI={};
function silkInit(){const X=220,Z=130,uv=new Float32Array(X*Z*2);for(let z=0;z<Z;z++)for(let x=0;x<X;x++){uv[(z*X+x)*2]=x/(X-1);uv[(z*X+x)*2+1]=z/(Z-1);}
 const idx=new Uint16Array((X-1)*(Z-1)*6);let k=0;for(let z=0;z<Z-1;z++)for(let x=0;x<X-1;x++){const i=z*X+x;idx.set([i,i+1,i+X,i+1,i+X+1,i+X],k);k+=6;}
 SI.vao=gl.createVertexArray();gl.bindVertexArray(SI.vao);const b=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,b);gl.bufferData(gl.ARRAY_BUFFER,uv,gl.STATIC_DRAW);
 gl.enableVertexAttribArray(0);gl.vertexAttribPointer(0,2,gl.FLOAT,false,0,0);const ib=gl.createBuffer();gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER,ib);gl.bufferData(gl.ELEMENT_ARRAY_BUFFER,idx,gl.STATIC_DRAW);
 gl.bindVertexArray(null);SI.count=idx.length;SI.ready=true;}
function silkFrame(dt,t){if(!SI.ready)silkInit();use(P.sky,{...common(t)});draw(HDR);
 const eye=[Math.sin(t*.06)*.6,1.05+Math.sin(t*.05)*.12,1.9],PV=mul(persp(.85,W/H,.05,40),look(eye,[0,.05,-3.6],[0,1,0]));
 gl.bindFramebuffer(gl.FRAMEBUFFER,HDR.f);gl.viewport(0,0,W,H);gl.enable(gl.DEPTH_TEST);gl.clear(gl.DEPTH_BUFFER_BIT);
 use(P.silk,{uPV:PV,uHist:histTex,uHead:head,uTime:t,uBass:bass,uBeat:beat,uEye:eye,uP0:pal[0],uP1:pal[1],uP2:pal[2],uP3:pal[3]});
 gl.bindVertexArray(SI.vao);gl.drawElements(gl.TRIANGLES,SI.count,gl.UNSIGNED_SHORT,0);gl.bindVertexArray(null);gl.disable(gl.DEPTH_TEST);return{exposure:1.,bloom:.65,threshold:.8};}
function liquidFrame(dt,t){use(P.liquid,{...common(t),uCover:coverTex,uAmbient:opts.underUi?1:0});draw(HDR);return{exposure:1.,bloom:.45,threshold:1.1};}
const FRAMES={fluid:fluidFrame,dust:dustFrame,silk:silkFrame,ambient:liquidFrame};
// ---------- Loop ----------
let style=Math.max(0,STYLES.findIndex(s=>s.id===opts.style)),scale=1,frames=0,fpsT=0,prev=performance.now(),raf=0,alive=true;
function frame(ts){const dt=Math.min(.1,(ts-prev)/1000);prev=ts;const t=ts/1000;
 if(!alive)return;if(document.hidden){raf=requestAnimationFrame(frame);return;}const dpr=Math.min(devicePixelRatio||1,2);let w=Math.max(16,Math.round((cv.clientWidth||innerWidth)*dpr*scale)),h=Math.max(16,Math.round((cv.clientHeight||innerHeight)*dpr*scale));const big=Math.max(1,Math.sqrt(w*h/(2560*1440)));w=Math.round(w/big);h=Math.round(h/big);
 if(cv.width!==w||cv.height!==h){cv.width=w;cv.height=h;}
 if(gl&&P.composite){analyse(dt,t);ensureTargets(w,h);const r=FRAMES[STYLES[style].id](dt,t);bloomPass(r.threshold);
  use(P.composite,{uHdr:HDR.t,uBloom:MIPS[0].t,bloom:r.bloom,exposure:r.exposure*(opts.underUi?.78:1),uTime:t});draw(null);}
 frames++;if(ts-fpsT>1000){const fps=frames*1000/(ts-fpsT);opts.onFps?.(Math.round(fps),w,h);if(opts.adapt!==false){if(fps<45&&scale>.5)scale-=.1;else if(fps>58&&scale<1)scale=Math.min(1,scale+.05);}frames=0;fpsT=ts;}
 raf=requestAnimationFrame(frame);}
raf=requestAnimationFrame(frame);

if(opts.cover)setCover(opts.cover);
return{
 setStyle(id){const i=STYLES.findIndex(s=>s.id===id);if(i>=0)style=i;},get style(){return STYLES[style].id;},
 setCover,
 stop(){alive=false;cancelAnimationFrame(raf);gl.getExtension('WEBGL_lose_context')?.loseContext();},
};
}
