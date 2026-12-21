// Offline artwork generator. Run with Node from any directory.
// x points right, y points up, z points out of the screen toward the viewer.
import { mkdirSync, writeFileSync } from 'node:fs';
import { deflateSync } from 'node:zlib';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';

const root=fileURLToPath(new URL('../',import.meta.url));
const out=join(root,'assets'), dist=join(root,'dist');
for(const dir of [out,dist]) mkdirSync(dir,{recursive:true});
const tau=2*Math.PI, {sin,cos,abs,min,max,round,floor}=Math;
const triangles=[], sections=40;
const palette=['000000','341821','552327','813527','ae5026','cc722d',
    'e79b39','ffc653','ffe189','fff2b5','601d2e','a02b32','d94532','fc7350',
    '733c22','995922','bc762b','f0a540'];
const ring=fn=>Array.from({length:sections},(_,i)=>fn(tau*i/sections));
function strip(a,b,material) {
    for(let i=0;i<a.length;i++) {
        const j=(i+1)%a.length;
        triangles.push([a[i],a[j],b[j],material],[a[i],b[j],b[i],material]);
    }
}
function loft(rings) {
    let previous;
    for(const [material,fn] of rings) {
        const next=ring(fn);
        if(previous) strip(previous,next,material);
        previous=next;
    }
}

// The brim is a double-sided curved shell with a rolled bound edge.
// The front dips, the sides curl upward, and the back sweeps out.
function brim(r,dy) {
    return a=>{
        const s=sin(a),c=cos(a), f=(r-.52)/.48;
        const curl=1.02*s*s-.37*c-.42+.17*sin(2*a+.8);
        return [6.55*r*s*(1+.026*c),dy+f*curl-.24*sin(f*Math.PI),
                6.80*r*c-.15*f+.11*s*s];
    };
}
loft([[null,brim(.52,-.25)],['under',brim(.72,-.33)],['weave',brim(.81,-.38)],['under',brim(.95,-.39)],
    ['binding',brim(1,-.22)],['edge',brim(1,.35)],['edge',brim(.94,.48)],
    ['straw',brim(.86,.18)],['straw',brim(.72,.15)],['shade',brim(.55,.10)]]);

// Oval crown with a front pinch, tapered sides and an indented top.
function crown(rx,rz,h,pinch=0) {
    return a=>{
        const x=sin(a),z=cos(a);
        const pleats=1-pinch*Math.pow(max(0,z),2)*Math.pow(sin(2*a),2);
        return [rx*x*pleats-.13*h/5,h+.18*z*h/5+.07*cos(a*2),rz*z*pleats-.12*h/5];
    };
}
loft([[null,crown(3.84,4.15,-.25)],['crown',crown(3.82,4.10,1.65)],
    ['crown',crown(3.42,3.70,3.7,.13)],['crown',crown(2.83,3.14,4.97,.20)],
    ['crown',crown(2.38,2.75,5.35,.14)],['crown',crown(1.81,2.14,5.56,.08)],
    ['dent',crown(1.12,1.52,5.02)],['dent',crown(0,0,4.96)]]);
// The dark inner lining is visible when looking up.
loft([[null,crown(3.84,4.15,-.25)],['lining',crown(3.54,3.86,.34)],
    ['inside',crown(2.93,3.45,2.52)],['inside',crown(0,0,3.43)]]);
// Woven brick-red ribbon with a dark welt, a folded side knot and a brass pin.
loft([[null,crown(3.98,4.24,.08)],['welt',crown(4.03,4.29,.34)],
    ['ribbon',crown(3.98,4.26,1.78)],['welt',crown(3.87,4.14,1.96)]]);
function fold(a,outline,material) {
    const pts=outline.map(([u,h,d])=>[(3.98+d)*sin(a)+u*cos(a),h,(4.25+d)*cos(a)-u*sin(a)]);
    for(let i=1;i+1<pts.length;i++) triangles.push([pts[0],pts[i],pts[i+1],material]);
}
const knot=-1.08;
fold(knot,[[-1.75,1.89,.04],[-.1,1.4,.55],[0,.49,.58],[-1.67,.04,.10]],'fold');
fold(knot,[[.22,.47,.51],[1.59,.1,.05],[1.71,1.75,.09],[.1,1.39,.56]],'fold');
fold(knot,[[-.70,.31,.77],[.61,.31,.77],[.61,1.73,.77],[-.70,1.73,.77]],'pin');

// A low-poly cut designed for a 16-pixel tile. Broad planes, a raked
// forelock and a stepped nape do the work instead of individual strands.
const hat=triangles.splice(0);
const hairTones=['000000','493a42','a78e84','ffe7c2'];
// Five hand-shaped cross sections. The bottom ring leaves the forehead
// and ears open. The dips in the last four sectors taper around the nape.
const edge=[2.05,2.4,1.4,-.6,-2.45,-4.1,-4.9,-4.35,-2.5,-.92,1.55,1.62];
const radius=[4.45,4.43,4.36,4.4,4.45,4.64,4.86,4.76,4.55,4.32,4.4,4.64];
let prev;
for(const [i,t] of [0,.34,.63,.84,1].entries()) {
    const loop=edge.map((y,k)=>{
        const a=tau*k/edge.length,b=Math.acos(y/5.95)*t;
        const r=sin(b)*radius[k];
        return [r*sin(a)-.52*(1-t),5.95*cos(b),1.02*r*cos(a)-.26];
    });
    if(prev) strip(prev,loop,i===4?'roots':'cap');
    prev=loop;
}
// Each lock is a solid five-sided wedge with a broad lit ridge, two
// shoulders and a dark lower lip. Widths are measured in sprite pixels.
function tuft(path,across,out) {
    const profile=[[1,-.4],[.70,.55],[-.32,1],[-1,.14],[-.65,-.57]];
    let last;
    for(const [x,y,z,w,h] of path){
        const loop=profile.map(([u,v])=>[x,y,z].map((p,i)=>p+w*u*across[i]+h*v*out[i]));
        if(last) strip(last,loop,'tuft');
        last=loop;
    }
}
// Long diagonal sweep, pointed fringe and the shorter half of the part.
tuft([[2.5,3.7,1.8,0,0],[1.1,4.9,2.4,1.47,1.37],[-1.3,4.23,3.44,1.82,1.32],
      [-3.48,2.60,3.15,1.23,1.04],[-5.07,.70,1.36,0,0]],[-.54,.80,-.23],[0,.31,.95]);
tuft([[2.38,3.84,2.28,0,0],[1.1,3.09,4.10,1.30,1.10],[-1.18,2.23,4.62,1.28,.80],
      [-3.62,1.38,2.89,0,0]],[-.26,.94,0],[0,.09,1]);
tuft([[1.23,4.44,1.55,0,0],[2.91,3.68,2.7,1.25,1.05],[3.99,1.92,2.03,1.10,.88],
      [4.52,-.38,.35,0,0]],[-.52,.44,.78],[.76,.21,.61]);
for(const s of [-1,1]){
    // A single wide temple mass, a shorter sideburn and a pointed nape.
    tuft([[2.1*s,4.42,1.74,0,0],[3.99*s,2.94,.32,1.73,1.07],
          [4.38*s,.71,-1.54,1.55,.86],[3.93*s,-2.87,-2.9,0,0]],
          [0,.52,-.85],[s,.10,0]);
    tuft([[3.21*s,3.5,1.98,0,0],[4.24*s,1.68,1.04,.85,.73],
          [4.57*s,-1.05,-.30,0,0]],[0,.17,1],[s,0,0]);
    tuft([[.5*s,4.7,-1.11,0,0],[2.66*s,2.42,-3.69,1.92,.96],
          [3.06*s,-.93,-3.67,1.68,1.04],[2.01*s,-4.86,-2.9,0,0]],
          [.78*s,0,.62],[.57*s,0,-.82]);
}
tuft([[-.35,4.35,-1.6,0,0],[.31,2.03,-4.55,1.84,.81],[-.36,-1.55,-4.68,1.67,.7],
      [.22,-5.21,-3.05,0,0]],[1,0,0],[0,0,-1]);
const hair=triangles.splice(0);

const N=16, S=8, W=N*S;
const paletteSteps={cap:[1,2,2,2,3],roots:[1,1,2,2,2],tuft:[1,2,2,3,3],
    crown:[3,4,5,6,7,8,9],dent:[4,5,6,7],shade:[4,5,6],
    straw:[5,6,7,8],binding:[3,4,5,6],edge:[5,6,7,8,9],under:[15,16,17],weave:[14,15,16],
    lining:[1,2,3],inside:[1,2],welt:[2,10,11],ribbon:[10,11,12,13],
    fold:[10,11,12],pin:[6,8,9]};
function shade(mat,nx,ny,nz) {
    const l=Math.hypot(nx,ny,nz)||1;
    const light=(-.60*nx+.77*ny+.27*nz)/l;
    const colors=paletteSteps[mat];
    let t=max(0,min(.999,.28+.72*light));
    if (mat==='under'||mat==='weave') t=max(0,min(.999,.45-.85*nx/l+.28*nz/l));
    if(mat==='tuft') t=max(.03,t-.05);
    if (mat==='inside') t=0;
    if (mat==='fold') t=.70;
    return colors[floor(t*colors.length)];
}
const brimParts=new Set(['under','weave','binding','edge','straw','shade']);
function render(mesh,col,row,colors) {
    const isHair=mesh===hair;
    const pivot=isHair?8:9.61;
    const yaw=col*tau/16;
    // Row = camera elevation after yaw. A profile has the same range of
    // top and underside views as the front. Screen roll is applied in game.
    const inclination=(row-7)*(row<7?32/7:32/8);
    const elevation=(9+inclination)*tau/360;
    const cy=cos(yaw),sy=sin(yaw),ce=cos(elevation),se=sin(elevation);
    const depth=new Float32Array(W*W).fill(-Infinity), ink=new Uint8Array(W*W);
    const rearDepth=depth.slice(),rearInk=ink.slice();
    function project([x,y,z]) {
        const u=x*cy+z*sy, v=z*cy-x*sy;
        // v is the signed distance from the plane through the skull.
        // Keep the roots seated on the forehead. The outer sweep and
        // nape retain their full depth, the low front locks bend with
        // the brow instead of crossing the eyes during a nod.
        const roots=isHair ? max(0,min(1,(4.4-y)/3))*max(0,min(1,z/2.3))*max(0,min(1,v/2)) : 0;
        const seat=roots*.86*(v*(se-sin(9*tau/360))-y*(ce-cos(9*tau/360)));
        // Narrow the low temple in profile. Give the visible eye room
        // between the fringe and sideburn, even on the lowest row.
        let screenY=pivot-y*ce+v*se-seat;
        if(isHair && z>0 && abs(x)>2.8) {
            const temple=min(1,(abs(x)-2.8)/1.1)*min(1,z/1.55)*abs(sy);
            screenY-=temple*max(0,screenY-(pivot-1.1));
        }
        return [8+u,screenY,y*se+v*ce,v];
    }
    for(const [a,b,c,mat] of mesh) {
        const [x,y,z,q]=project(a),[bx,by,bz,bq]=project(b),[cx,cy2,cz,cq]=project(c);
        const split=isHair||brimParts.has(mat),inside=mat==='inside'||mat==='lining';
        const ux=bx-x,uy=by-y,uz=bz-z,vx=cx-x,vy=cy2-y,vz=cz-z;
        const det=ux*vy-uy*vx;
        if(abs(det)<1e-7) continue;
        const sign=Math.sign(det);
        const color=shade(mat,sign*(uy*vz-uz*vy),-sign*(uz*vx-ux*vz),abs(det));
        const x0=max(0,floor(min(x,bx,cx)*S)),x1=min(W-1,floor(max(x,bx,cx)*S));
        const y0=max(0,floor(min(y,by,cy2)*S)),y1=min(W-1,floor(max(y,by,cy2)*S));
        for(let j=y0;j<=y1;j++)for(let i=x0;i<=x1;i++){
            const dx=(i+.5)/S-x,dy=(j+.5)/S-y;
            const u=(dx*vy-dy*vx)/det,v=(ux*dy-uy*dx)/det;
            if(u<0||v<0||u+v>1.000001)continue;
            const p=j*W+i, d=z+u*uz+v*vz;
            if(d>depth[p]){depth[p]=d;ink[p]=color;}
            if((inside||(split && q+u*(bq-q)+v*(cq-q)<0)) && d>rearDepth[p]){
                rearDepth[p]=d;rearInk[p]=color;
            }
        }
    }
    // Use the same visibility vote for both pieces. Pick the outline once,
    // around the complete silhouette, so the split never adds a seam.
    const tile=new Uint8Array(N*N),back=tile.slice(),front=tile.slice();
    const counts=new Uint8Array(colors.length),far=counts.slice(),visible=counts.slice();
    function winner(hist){
        let best=1;
        for(let k=2;k<hist.length;k++) if(hist[k]>hist[best])best=k;
        return best;
    }
    for(let y=0;y<N;y++)for(let x=0;x<N;x++) {
        counts.fill(0);far.fill(0);visible.fill(0);
        let rearHits=0;
        for(let j=0;j<S;j++)for(let i=0;i<S;i++){
            const p=(y*S+j)*W+x*S+i;
            counts[ink[p]]++;far[rearInk[p]]++;
            if(ink[p] && depth[p]===rearDepth[p]){visible[ink[p]]++;rearHits++;}
        }
        const p=y*N+x, best=winner(counts);
        if(counts[0]>=S*S*.98)continue;
        tile[p]=counts[0]<S*S*.50?best:1;
        const behind=tile[p]===1?rearHits*2>S*S-counts[0]:visible[best]*2>counts[best];
        if(behind) back[p]=tile[p];
        else {
            front[p]=tile[p];
            if(far[0]<S*S*.50)back[p]=winner(far);
        }
    }
    for(let y=0;y<N;y++)for(let x=0;x<N;x++){
        const p=y*N+x;
        if(tile[p])continue;
        for(const t of [x?p-1:-1,x+1<N?p+1:-1,p-N,p+N]){
            if(tile[t]>1){ (front[t]?front:back)[p]=1;break; }
        }
    }
    return {front,back};
}
function bake(name,mesh,colors) {
    const rgba=colors.map((s,i)=>[...Buffer.from(s,'hex'),i===0?0:255]);
    const combined=Buffer.alloc(256*256*4),near=Buffer.alloc(combined.length),far=Buffer.alloc(combined.length);
    const unique=new Set();
    for(let row=0;row<16;row++)for(let col=0;col<16;col++){
        const {front,back}=render(mesh,col,row,colors);
        const tile=front.map((v,i)=>v||back[i]);
        for(let i=0;i<256;i++){
            if(tile[i]>1 && ((i&15)===0||(i&15)===15||i<16||i>=240))
                throw Error('Clipped '+name+' tile at '+col+','+row+' pixel '+i);
            const p=4*((row*16+(i>>4))*256+col*16+i%16);
            combined.set(rgba[tile[i]],p);near.set(rgba[front[i]],p);far.set(rgba[back[i]],p);
        }
        if(!front.some(v=>v>1)||!back.some(v=>v>1)) throw Error('Missing layer '+name+' '+col+','+row);
        unique.add(Buffer.from(tile).toString('hex'));
    }
    if(unique.size!==256)throw Error(name+' duplicate poses');
    if(mesh===hair){
        const tones=new Set();
        for(const layer of [near,far,combined]) for(let i=0;i<layer.length;i+=4)
            if(layer[i+3]) tones.add(layer.readUInt32BE(i));
        if(tones.size!==3) throw Error('Expected exactly three opaque hair colors');
    }
    png(join(out,name+'-front.png'),1,near);
    png(join(out,name+'-back.png'),1,far);
    png(join(out,name+'.png'),1,combined);
    png(join(dist,(mesh===hat?'StrawHat':'Hair')+'-4x.png'),4,combined);
    console.log({name,triangles:mesh.length,unique:unique.size,resolution:'256x256',tiles:'16x16'});
}
function u32(n){const b=Buffer.alloc(4);b.writeUInt32BE(n>>>0);return b;}
function chunk(name,data) {
    const block=Buffer.concat([Buffer.from(name),data]);
    let crc=0xffffffff;
    for(const byte of block) {
        crc^=byte;
        for(let j=0;j<8;j++) crc=(crc>>>1)^((crc&1)?0xedb88320:0);
    }
    return Buffer.concat([u32(data.length),block,u32(~crc)]);
}
function png(path,zoom,sheet) {
    const n=256*zoom,scan=Buffer.alloc(n*(4*n+1));
    for(let y=0;y<n;y++)for(let x=0;x<n;x++){
        const i=(floor(y/zoom)*256+floor(x/zoom))*4;
        scan.writeUInt32BE(sheet.readUInt32BE(i),y*(4*n+1)+1+4*x);
    }
    const header=Buffer.concat([u32(n),u32(n),Buffer.from([8,6,0,0,0])]);
    writeFileSync(path,Buffer.concat([Buffer.from('89504e470d0a1a0a','hex'),chunk('IHDR',header),
        chunk('IDAT',deflateSync(scan,{level:9})),chunk('IEND',Buffer.alloc(0))]));
}
bake('straw-hat',hat,palette);
bake('swept-hair',hair,hairTones);
