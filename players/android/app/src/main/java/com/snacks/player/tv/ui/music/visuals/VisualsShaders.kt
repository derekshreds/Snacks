package com.snacks.player.tv.ui.music.visuals

/**
 * The visuals' GLSL ES 3.00, exactly the desktop's (players/desktop/renderer/js/music/visuals/engine.js), written by
 * players/android/scripts/sync-visual-shaders.py; VisualsShadersTest fails when the two drift. Do not edit by hand.
 */
object VisualsShaders {
    const val V2 = """#version 300 es
layout(location=0) in vec2 a;uniform vec2 texel;out vec2 vUv,vL,vR,vT,vB;
void main(){vUv=a*.5+.5;vL=vUv-vec2(texel.x,0.);vR=vUv+vec2(texel.x,0.);vT=vUv+vec2(0.,texel.y);vB=vUv-vec2(0.,texel.y);gl_Position=vec4(a,0.,1.);}"""
    const val F2 = """#version 300 es
precision highp float;precision highp sampler2D;in vec2 vUv,vL,vR,vT,vB;out vec4 o;
uniform vec3 uP0,uP1,uP2,uP3;uniform float uTime,uBass,uMid,uHigh,uBeat,uBeatAge;uniform vec2 uRes;
vec3 pal(float t){t=fract(t)*4.;vec3 c=mix(uP0,uP1,smoothstep(0.,1.,t));c=mix(c,uP2,smoothstep(1.,2.,t));c=mix(c,uP3,smoothstep(2.,3.,t));return mix(c,uP0,smoothstep(3.,4.,t));}
"""
    const val DUST_UPDATE = """#version 300 es
precision highp float;layout(location=0) in vec3 aPos;layout(location=1) in vec3 aVel;out vec3 oPos;out vec3 oVel;
uniform float uTime,uDt,uBass,uMid,uKick,uSide;uniform sampler2D uSpec;
vec3 flow(vec3 p,float t){return vec3(2.7*cos(2.7*p.y+.3*t)-1.9*cos(1.9*p.z+1.1*t),2.3*cos(2.3*p.z-.7*t)-1.5*cos(1.5*p.x-.8*t),2.1*cos(2.1*p.x+.5*t)-1.7*cos(1.7*p.y+t));}
float h1(float n){return fract(sin(n)*43758.5453);}
void main(){int side=int(uSide),id=gl_VertexID;vec2 ij=vec2(float(id%side),float(id/side))/(uSide-1.);vec3 home=vec3((ij-.5)*2.,0.);
 float sp=texture(uSpec,vec2(.04+abs(ij.x-.5)*1.1,.5)).r;home.z+=pow(sp,2.2)*.5*(1.-abs(ij.y-.5)*1.4);
 vec3 p=aPos,v=aVel;float loose=clamp(uBass*.9+uMid*.4,0.,1.);
 v+=(home-p)*(7.-4.5*loose)*uDt;v+=(flow(p*1.4+vec3(0.,0.,uTime*.15),uTime*.6)+flow(p*3.1,uTime*.9)*.4)*(.12+loose*1.4)*uDt;
 float h=h1(float(id)*.1234);vec3 dir=normalize(vec3(p.xy+vec2(h-.5,h1(h*91.7)-.5)*.7,.9+h));v+=dir*uKick*(1.2+3.5*h*h);
 v*=exp(-uDt*3.);oPos=p+v*uDt;oVel=v;}"""
    const val DUST_DRAW_V = """#version 300 es
precision highp float;layout(location=0) in vec3 aPos;uniform mat4 uPV;uniform float uSide,uSize;uniform sampler2D uCover;out vec3 vCol;out float vAway;
void main(){int side=int(uSide),id=gl_VertexID;vec2 ij=vec2(float(id%side),float(id/side))/(uSide-1.);vec3 home=vec3((ij-.5)*2.,0.);
 vCol=textureLod(uCover,ij,0.).rgb;vAway=clamp(length(aPos.xy-home.xy)*2.+abs(aPos.z)*.6,0.,1.);vec4 c=uPV*vec4(aPos,1.);gl_Position=c;gl_PointSize=max(1.,uSize/c.w*(1.+vAway*.6));}"""
    const val DUST_DRAW_F = """#version 300 es
precision highp float;in vec3 vCol;in float vAway;uniform float uGain;out vec4 o;
void main(){vec2 d=gl_PointCoord-.5;float r=dot(d,d);if(r>.25)discard;o=vec4(vCol*smoothstep(.25,0.,r)*uGain*(1.+vAway*3.),1.);}"""
    const val SILK_V = """#version 300 es
precision highp float;layout(location=0) in vec2 aUV;uniform mat4 uPV;uniform sampler2D uHist;uniform float uHead,uTime,uBass;out vec3 vPos,vN;out float vH,vD;
float H(vec2 uv){float x=uv.x*2.-1.;float row=(mod(uHead-uv.y*63.+128.,64.)+.5)/64.;float s=texture(uHist,vec2(.05+abs(x)*.5,row)).r;
 return pow(s,1.8)*.62*exp(-x*x*2.)+.06*sin(x*5.+uv.y*8.-uTime*.7)*(.5+uBass)+.025*sin(x*12.-uTime*1.2+uv.y*19.);}
void main(){vec2 uv=aUV;float h=H(uv),e=1./220.,f=1./130.;float hu=(H(uv+vec2(e,0.))-H(uv-vec2(e,0.)))/(2.*e),hv=(H(uv+vec2(0.,f))-H(uv-vec2(0.,f)))/(2.*f);
 vN=normalize(vec3(-7.*hu,44.8,6.4*hv));vec3 p=vec3((uv.x*2.-1.)*3.2,h,-uv.y*7.);vPos=p;vH=h;vD=uv.y;gl_Position=uPV*vec4(p,1.);}"""
    const val SILK_F = """#version 300 es
precision highp float;in vec3 vPos,vN;in float vH,vD;out vec4 o;uniform vec3 uEye,uP0,uP1,uP2,uP3;uniform float uTime,uBeat;
vec3 pal(float t){t=fract(t)*4.;vec3 c=mix(uP0,uP1,smoothstep(0.,1.,t));c=mix(c,uP2,smoothstep(1.,2.,t));c=mix(c,uP3,smoothstep(2.,3.,t));return mix(c,uP0,smoothstep(3.,4.,t));}
void main(){vec3 n=normalize(vN);if(!gl_FrontFacing)n=-n;vec3 v=normalize(uEye-vPos);vec3 l1=normalize(vec3(-.5,.7,-.8)),l2=normalize(vec3(.7,.3,.5));
 float nv=max(dot(n,v),0.),fres=pow(1.-nv,5.);float s1=pow(max(dot(n,normalize(l1+v)),0.),120.),s2=pow(max(dot(n,normalize(l2+v)),0.),36.);
 vec3 irid=pal(nv*1.3+vH*1.2+vD*.4+uTime*.02);vec3 c=pal(.1+vD*.3)*.025*(.3+max(dot(n,l1),0.))+irid*fres*.9+mix(vec3(1.),pal(.6),.5)*s1*4.+pal(.85)*s2*.7;
 c+=irid*pow(clamp(vH*1.9,0.,1.),3.)*(.9+uBeat*1.2);o=vec4(c*exp(-vD*2.3),1.);}"""
    const val FEEDBACK_F = """#version 300 es
precision highp float;out vec4 o;void main(){o=vec4(0.);}"""

    /** The full-screen passes, each appended to [F2] and run with [V2], by the desktop's names. */
    val PASSES: Map<String, String> = linkedMapOf(
        "splats" to """uniform sampler2D uTarget;uniform float aspect,count;uniform vec4 uPts[6],uCols[6];
void main(){vec3 c=texture(uTarget,vUv).xyz;for(int i=0;i<6;i++){if(float(i)>=count)break;vec2 p=vUv-uPts[i].xy;p.x*=aspect;c+=exp(-dot(p,p)/uPts[i].z)*uCols[i].rgb;}o=vec4(c,1.);}""",
        "advect" to """uniform sampler2D uVelocity,uSource;uniform float dt,dissipation;uniform vec2 simTexel;
void main(){vec2 c=vUv-dt*texture(uVelocity,vUv).xy*simTexel;o=vec4(texture(uSource,c).rgb/(1.+dissipation*dt),1.);}""",
        "divergence" to """uniform sampler2D uVelocity;
void main(){float L=texture(uVelocity,vL).x,R=texture(uVelocity,vR).x,T=texture(uVelocity,vT).y,B=texture(uVelocity,vB).y;vec2 C=texture(uVelocity,vUv).xy;
 if(vL.x<0.)L=-C.x;if(vR.x>1.)R=-C.x;if(vT.y>1.)T=-C.y;if(vB.y<0.)B=-C.y;o=vec4(.5*(R-L+T-B),0.,0.,1.);}""",
        "vorticity" to """uniform sampler2D uVelocity;uniform float curl,dt;uniform vec2 texel;
float cu(vec2 u){return .5*(texture(uVelocity,u+vec2(texel.x,0.)).y-texture(uVelocity,u-vec2(texel.x,0.)).y-texture(uVelocity,u+vec2(0.,texel.y)).x+texture(uVelocity,u-vec2(0.,texel.y)).x);}
void main(){float L=cu(vL),R=cu(vR),T=cu(vT),B=cu(vB),C=cu(vUv);
 vec2 f=.5*vec2(abs(T)-abs(B),abs(R)-abs(L));f/=length(f)+1e-4;f*=curl*C;f.y*=-1.;vec2 v=texture(uVelocity,vUv).xy+f*dt;o=vec4(clamp(v,-1000.,1000.),0.,1.);}""",
        "pressure" to """uniform sampler2D uPressure,uDivergence;uniform float scale;
void main(){float L=texture(uPressure,vL).x,R=texture(uPressure,vR).x,T=texture(uPressure,vT).x,B=texture(uPressure,vB).x;o=vec4((scale*(L+R+B+T)-texture(uDivergence,vUv).x)*.25,0.,0.,1.);}""",
        "gradient" to """uniform sampler2D uPressure,uVelocity;
void main(){float L=texture(uPressure,vL).x,R=texture(uPressure,vR).x,T=texture(uPressure,vT).x,B=texture(uPressure,vB).x;o=vec4(texture(uVelocity,vUv).xy-vec2(R-L,T-B),0.,1.);}""",
        "fluidShow" to """uniform sampler2D uDye;
void main(){vec3 c=texture(uDye,vUv).rgb;float l=length(texture(uDye,vL).rgb),r=length(texture(uDye,vR).rgb),t=length(texture(uDye,vT).rgb),b=length(texture(uDye,vB).rgb);
 vec3 n=normalize(vec3(l-r,b-t,.6));float lit=.75+.45*max(dot(n,normalize(vec3(-.4,.5,1.))),0.);float spec=pow(max(dot(n,normalize(vec3(-.25,.35,1.))),0.),24.);
 vec3 bg=mix(uP0,uP1,.3)*.015*(1.-.6*length(vUv-.5));o=vec4(bg+c*lit+spec*length(c)*.35,1.);}""",
        "sky" to """void main(){vec2 p=vUv-.5;vec3 c=mix(uP0,uP1,smoothstep(1.,-.1,vUv.y)*.6)*.05;c+=uP2*exp(-length(p*vec2(1.,2.4)-vec2(0.,.04))*5.)*(.05+uBass*.12);o=vec4(c,1.);}""",
        "liquid" to """uniform sampler2D uCover;uniform float uAmbient;
float spec(float x){return 0.;}
void main(){vec2 uv=(gl_FragCoord.xy-.5*uRes)/uRes.y;float r=length(uv),ang=atan(uv.y,uv.x);
 vec2 bu=uv*.42+.5+vec2(sin(uTime*.07),cos(uTime*.05))*.04;vec3 bg=textureLod(uCover,bu,6.).rgb*.35;
 float rip=sin(r*34.-uTime*6.)*exp(-r*2.2)*(.003+.016*uBass)+sin(r*60.-uBeatAge*40.)*exp(-abs(r-uBeatAge*.8)*12.)*.012*max(0.,1.-uBeatAge);
 vec2 d=uv/max(r,1e-3)*rip*(1.+uAmbient*1.5);float size=mix(.33,1.05,uAmbient)*(1.+.05*uBeat+.035*uBass);float rot=sin(uTime*.2)*.04;
 vec2 p=mat2(cos(rot),-sin(rot),sin(rot),cos(rot))*(uv+d);vec2 cu=p/(2.*size)+.5;float ca=.004+.02*uHigh;
 float lod=uAmbient*3.;vec3 c=vec3(textureLod(uCover,cu+d*ca*40.,lod).r,textureLod(uCover,cu,lod).g,textureLod(uCover,cu-d*ca*40.,lod).b)*mix(1.,.55,uAmbient);
 vec2 qd=abs(p)-vec2(size-.035);float rr=length(max(qd,0.))+min(max(qd.x,qd.y),0.)-.035;float m=1.-smoothstep(0.,.003,rr);
 float glow=exp(-max(rr,0.)*16.)*(.22+uBass*.9+uBeat*.6);float shade=1.-.2*smoothstep(0.,.4,length(p+vec2(.2,-.2)));
 o=vec4(mix(bg*(1.-.7*exp(-max(rr,0.)*5.)),c*shade*(1.+.6*uBeat),m)+pal(ang/6.2831+uTime*.03)*glow*(1.-m)*1.4*(1.-uAmbient),1.);}""",
        "down" to """uniform sampler2D uSrc;uniform vec2 srcTexel;uniform float prefilter,threshold;
vec3 s(vec2 o2){return texture(uSrc,vUv+o2*srcTexel).rgb;}
void main(){vec3 c=s(vec2(0))*.125+(s(vec2(-2,2))+s(vec2(2,2))+s(vec2(-2,-2))+s(vec2(2,-2)))*.03125+(s(vec2(0,2))+s(vec2(-2,0))+s(vec2(2,0))+s(vec2(0,-2)))*.0625
 +(s(vec2(-1,1))+s(vec2(1,1))+s(vec2(-1,-1))+s(vec2(1,-1)))*.125;
 if(prefilter>.5){float br=max(c.r,max(c.g,c.b));float soft=clamp(br-threshold+.4,0.,.8);soft=soft*soft/1.6;c*=max(soft,br-threshold)/max(br,1e-4);}
 o=vec4(min(c,vec3(60.)),1.);}""",
        "up" to """uniform sampler2D uSrc;uniform vec2 srcTexel;
void main(){vec2 d=srcTexel;vec3 c=texture(uSrc,vUv+vec2(-d.x,d.y)).rgb+2.*texture(uSrc,vUv+vec2(0.,d.y)).rgb+texture(uSrc,vUv+d).rgb+2.*texture(uSrc,vUv+vec2(-d.x,0.)).rgb
 +4.*texture(uSrc,vUv).rgb+2.*texture(uSrc,vUv+vec2(d.x,0.)).rgb+texture(uSrc,vUv-d).rgb+2.*texture(uSrc,vUv+vec2(0.,-d.y)).rgb+texture(uSrc,vUv+vec2(d.x,-d.y)).rgb;o=vec4(c/16.,1.);}""",
        "composite" to """uniform sampler2D uHdr,uBloom;uniform float bloom,exposure;
vec3 aces(vec3 x){return clamp((x*(2.51*x+.03))/(x*(2.43*x+.59)+.14),0.,1.);}
void main(){vec2 dc=vUv-.5;float ca=.006*dot(dc,dc);vec3 h=vec3(texture(uHdr,vUv-dc*ca).r,texture(uHdr,vUv).g,texture(uHdr,vUv+dc*ca).b);
 vec3 c=aces((h+texture(uBloom,vUv).rgb*bloom)*exposure);c*=1.-.32*pow(length(dc)*1.3,2.4);c=pow(c,vec3(1./2.2));
 float g=fract(sin(dot(gl_FragCoord.xy+fract(uTime*7.)*97.,vec2(12.9898,78.233)))*43758.5453);o=vec4(c+(g-.5)*.03,1.);}""",
    )
}
