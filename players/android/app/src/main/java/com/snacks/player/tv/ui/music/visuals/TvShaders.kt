package com.snacks.player.tv.ui.music.visuals

/**
 * The TV's own passes, on the desktop's header ([VisualsShaders.F2]): the same fluid for a TV's GPU, where what costs is
 * texture reads (about half a billion a second on the owner's Mali-G52, shared with the window). Bilinear reads that average
 * 2×2 texels do the averaging: the bloom as a dual Kawase chain ([DOWN5], [UP8]) from the lit dye at half size
 * ([FLUID_BLOOM]); the dye lit where the picture is made ([FLUID_COMPOSITE]) instead of into a full-size HDR picture read
 * again; its advection and splats in one pass ([ADVECT_SPLATS]); and Now Playing's scrim drawn here ([COMPOSITE_SCRIM] for
 * the other styles), so the window over the visuals blends no full-screen gradient.
 */
object TvShaders {

    /** The page's scrim (BlurredCover: rgb(7 8 12) at .40 at the top, .55 at 55 %, .95 at the foot), over the picture. */
    private const val SCRIM = """uniform float uScrim;
vec3 scrim(vec3 c){float t=1.-vUv.y;float a=t<.55?mix(.4,.549,t/.55):mix(.549,.949,(t-.55)/.45);return mix(c,vec3(.0275,.0314,.0471),a*uScrim);}
"""

    /** The dye moved along the velocity and faded (the desktop's advect), plus this frame's splats (its splats). */
    const val ADVECT_SPLATS = """uniform sampler2D uVelocity,uSource;uniform float dt,dissipation,aspect,count;uniform vec2 simTexel;uniform vec4 uPts[6],uCols[6];
void main(){vec2 c=vUv-dt*texture(uVelocity,vUv).xy*simTexel;vec3 d=texture(uSource,c).rgb/(1.+dissipation*dt);
 for(int i=0;i<6;i++){if(float(i)>=count)break;vec2 p=vUv-uPts[i].xy;p.x*=aspect;d+=exp(-dot(p,p)/uPts[i].z)*uCols[i].rgb;}o=vec4(d,1.);}"""

    /** The desktop's fluidShow at a point: the dye lit as a surface, over the palette's faint ground. */
    private const val LIT = """uniform sampler2D uDye;uniform vec2 dyeTexel;
vec3 lit(vec2 u,vec3 c){float l=length(texture(uDye,u-vec2(dyeTexel.x,0.)).rgb),r=length(texture(uDye,u+vec2(dyeTexel.x,0.)).rgb),t=length(texture(uDye,u+vec2(0.,dyeTexel.y)).rgb),b=length(texture(uDye,u-vec2(0.,dyeTexel.y)).rgb);
 vec3 n=normalize(vec3(l-r,b-t,.6));float li=.75+.45*max(dot(n,normalize(vec3(-.4,.5,1.))),0.);float sp=pow(max(dot(n,normalize(vec3(-.25,.35,1.))),0.),24.);
 vec3 bg=mix(uP0,uP1,.3)*.015*(1.-.6*length(u-.5));return bg+c*li+sp*length(c)*.35;}
vec3 lit(vec2 u){return lit(u,texture(uDye,u).rgb);}
"""

    /** The desktop's bright-pass (down's prefilter). */
    private const val THRESHOLD = """uniform float threshold;
vec3 bright(vec3 c){float br=max(c.r,max(c.g,c.b));float soft=clamp(br-threshold+.4,0.,.8);soft=soft*soft/1.6;return min(c*max(soft,br-threshold)/max(br,1e-4),vec3(60.));}
"""

    /** The bloom's first level straight from the dye: one bilinear read averages the dye's 2×2 under the pixel, lit. */
    const val FLUID_BLOOM = LIT + THRESHOLD + """void main(){o=vec4(bright(lit(vUv)),1.);}"""

    /** A level down (dual Kawase): the centre and four bilinear corners, each the average of 2×2: a 4×4 footprint in 5 reads. */
    const val DOWN5 = THRESHOLD + """uniform sampler2D uSrc;uniform vec2 srcTexel;uniform float prefilter;
void main(){vec2 d=srcTexel;vec3 c=(texture(uSrc,vUv).rgb*4.+texture(uSrc,vUv-d).rgb+texture(uSrc,vUv+d).rgb+texture(uSrc,vUv+vec2(d.x,-d.y)).rgb+texture(uSrc,vUv+vec2(-d.x,d.y)).rgb)*.125;
 o=vec4(prefilter>.5?bright(c):min(c,vec3(60.)),1.);}"""

    /** A level up (dual Kawase): a tent of eight bilinear reads, added onto the level above. */
    const val UP8 = """uniform sampler2D uSrc;uniform vec2 srcTexel;
void main(){vec2 d=srcTexel*.5;vec3 c=texture(uSrc,vUv+vec2(-2.*d.x,0.)).rgb+texture(uSrc,vUv+vec2(2.*d.x,0.)).rgb+texture(uSrc,vUv+vec2(0.,2.*d.y)).rgb+texture(uSrc,vUv+vec2(0.,-2.*d.y)).rgb
 +2.*(texture(uSrc,vUv+d).rgb+texture(uSrc,vUv-d).rgb+texture(uSrc,vUv+vec2(d.x,-d.y)).rgb+texture(uSrc,vUv+vec2(-d.x,d.y)).rgb);o=vec4(c/12.,1.);}"""

    /** The desktop's splats, twelve at a time (two frames' worth for a fluid step every other frame). */
    const val SPLATS12 = """uniform sampler2D uTarget;uniform float aspect,count;uniform vec4 uPts[12],uCols[12];
void main(){vec3 c=texture(uTarget,vUv).xyz;for(int i=0;i<12;i++){if(float(i)>=count)break;vec2 p=vUv-uPts[i].xy;p.x*=aspect;c+=exp(-dot(p,p)/uPts[i].z)*uCols[i].rgb;}o=vec4(c,1.);}"""

    /** The desktop's composite with the lit dye as its picture (no colour fringes: two reads a pixel), then the scrim. */
    const val FLUID_COMPOSITE = LIT + SCRIM + """uniform sampler2D uBloom,uBloom2;uniform float bloom,exposure;
vec3 aces(vec3 x){return clamp((x*(2.51*x+.03))/(x*(2.43*x+.59)+.14),0.,1.);}
void main(){vec2 dc=vUv-.5;
 vec3 c=aces((lit(vUv)+(texture(uBloom,vUv).rgb+texture(uBloom2,vUv).rgb)*bloom)*exposure);c*=1.-.32*pow(length(dc)*1.3,2.4);c=pow(c,vec3(1./2.2));
 float g=fract(sin(dot(gl_FragCoord.xy+fract(uTime*7.)*97.,vec2(12.9898,78.233)))*43758.5453);o=vec4(scrim(c+(g-.5)*.03),1.);}"""

    /** The desktop's composite (the other styles), the scrim over it. */
    val COMPOSITE_SCRIM: String = run {
        val desktop = VisualsShaders.PASSES.getValue("composite")
        val ending = "o=vec4(c+(g-.5)*.03,1.);}"
        check(desktop.endsWith(ending)) { "the desktop's composite changed: update TvShaders.COMPOSITE_SCRIM" }
        val bloom = "texture(uBloom,vUv).rgb"
        check(desktop.contains(bloom)) { "the desktop's composite changed: update TvShaders.COMPOSITE_SCRIM" }
        SCRIM + "uniform sampler2D uBloom2;\n" + desktop.removeSuffix(ending).replace(bloom, "(texture(uBloom,vUv).rgb+texture(uBloom2,vUv).rgb)") +
            "o=vec4(scrim(c+(g-.5)*.03),1.);}"
    }
}
