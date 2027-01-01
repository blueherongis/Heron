# The drawings of Heron's component icons. make_icons.py turns them into SVG and PNG files, see README.md.
#
# Every icon is a round Heron-blue globe with one subject on it and, where it helps, a small mark at the lower right:
# an arrow for import or export, or a letter for the service (R for REST, W for WMS and WFS, S for Slippy, G for Google,
# C for Cesium, M for Mapbox, A for AWS, U for USGS). The Lite components have a white globe.
#
#   art()      the subjects, each one a piece of SVG on a 24 x 24 grid
#   mark()     the marks at the lower right
#   outline()  the thin black line around the shapes
#   icon()     puts globe, subject, black line and mark together
#   S          the list: which subject and mark each component gets, by tab group
#
# In a subject, everything before <!--c--> lies on the globe without a black line of its own, and everything after
# <!--o--> is drawn over the edge of the globe.
import math,re
K="#0b0f12"
WID=[1]   # the lines keep their width up to the pole; a darker spot there is fine
ROLL=[30]   # the globe leans to the right, so the pole is off the center line
TILT=[35,[-90,-25,15,48],45,22.5]   # tilt, latitude lines, longitude step and turn
CELLS=['BTWTB','WBTBW','TWBWT','WB']   # colors from the bottom row up, left to right as seen; last: the two colors that alternate around the pole
def art(F,T,B):
    D='#4FAFD6'   # a third, darker blue for parts that were see-through
    st=lambda w=1.5,c=None,x='':f'fill="none" stroke="{c or F}" stroke-width="{w}" stroke-linecap="round" stroke-linejoin="round" {x}'
    p=lambda d,f=None,x='':f'<path d="{d}" fill="{f or F}" {x}/>'
    l=lambda d,w=1.5,c=None,x='':f'<path d="{d}" {st(w,c,x)}/>'
    c=lambda x,y,r,f=None:f'<circle cx="{x}" cy="{y}" r="{r}" fill="{f or F}"/>'
    o=lambda x,y,r,w=1.5,col=None:f'<circle cx="{x}" cy="{y}" r="{r}" {st(w,col)}/>'
    r=lambda x,y,w,h=None,f=None,rx=.4:f'<rect x="{x}" y="{y}" width="{w}" height="{h or w}" rx="{rx}" fill="{f or F}"/>'
    A={}
    box=lambda x,y,s:f'<g transform="translate({x} {y}) scale({s})">'+p('M0 -8L7 -4.2L0 -.4L-7 -4.2Z')+p('M-7 -3L-.6 .5V8L-7 4.5Z',T)+f'<path d="M7 -3L.6 .5V8L7 4.5Z" fill="{F}" fill-opacity=".75"/></g>'
    pin=lambda inner:p('M12 3.4a6.6 6.6 0 0 1 6.6 6.6c0 4.4-6.6 10.8-6.6 10.8S5.4 14.4 5.4 10A6.6 6.6 0 0 1 12 3.4Z')+inner
    star='M12 6.1L13.15 8.6L15.9 8.9L13.85 10.75L14.4 13.4L12 12.05L9.6 13.4L10.15 10.75L8.1 8.9L10.85 8.6Z'
    A['yelp']=pin(p(star,B))
    A['srs']=o(12,12,8,1.8)+f'<ellipse cx="12" cy="12" rx="3.6" ry="8" {st(1.6)}/>'+l('M4 12H20',1.6)
    A['anchor']=o(12,5.8,2,1.5)+l('M12 7.8V20M8.4 10.8H15.6M4.6 13.6C5 17.8 8.4 20 12 20S19 17.8 19.4 13.6M3.6 15.6L4.6 13.4L6.8 14.6M20.4 15.6L19.4 13.4L17.2 14.6',1.6)
    drop=lambda x,y,s,f=None:f'<path transform="translate({x} {y}) scale({s})" d="M0 -8C3 -3.6 5.4 -.8 5.4 2.6A5.4 5.4 0 0 1 -5.4 2.6C-5.4 -.8 -3 -3.6 0 -8Z" fill="{f or F}"/>'
    hash_=lambda x,y,s:f'<g transform="translate({x} {y}) scale({s})">'+l('M-1.4 -4L-2.6 4M2.6 -4L1.4 4M-4 -1.5H4M-4 1.5H4',1.6)+'</g>'
    A['sdiff']=c(9.4,9.6,5.8)+c(14.8,14.6,5.2,K)+c(14.8,14.6,4.2,T)
    A['gear']=''.join(f'<rect x="10.3" y="3.6" width="3.4" height="4" rx=".6" fill="{F}" transform="rotate({a} 12 12)"/>' for a in range(0,360,45))+o(12,12,4.8,2.8)
    # dashed square on the outer pixels: 3 on, 2 off, 4 in the middle, so all sides match and the corners are closed
    px=lambda x,y,w,h:f'<rect class="line" x="{x}" y="{y}" width="{w}" height="{h}" fill="{K}"/>'
    D5=[(0,3),(5,3),(10,4),(16,3),(21,3)]
    dashed=''.join(px(a,0,w,1)+px(a,23,w,1)+px(0,a,1,w)+px(23,a,1,w) for a,w in D5)
    frame=l('M1.8 7V1.8H7M17 1.8H22.2V7M7 22.2H1.8V17',2); pinr=f'<path d="M18 1.4a4.4 4.4 0 0 1 4.4 4.4c0 2.8-4.4 7-4.4 7s-4.4-4.2-4.4-7a4.4 4.4 0 0 1 4.4-4.4Z" fill="{F}"/>'+c(18,5.8,1.7,B)
    # round tile: the same subjects, refitted so that nothing leaves a circle
    def globe(fill=True,tilt=TILT[0],lats=TILT[1],step=TILT[2],turn=TILT[3],R=11.2,hole=None):
        # hole=(row from the bottom, column, color): one cell without data
        # a real globe seen from slightly above (parallel view): lat/lon to screen, with 'front' telling if the point faces us
        t=math.radians(tilt); ro=math.radians(ROLL[0])
        def at(la,lo):
            la,lo=math.radians(la),math.radians(lo); x,y,z=math.cos(la)*math.sin(lo),math.sin(la),math.cos(la)*math.cos(lo)
            x,y,z=x,y*math.cos(t)-z*math.sin(t),y*math.sin(t)+z*math.cos(t)
            return x*math.cos(ro)+y*math.sin(ro),y*math.cos(ro)-x*math.sin(ro),z
        def scr(q):
            x,y,z=q
            if z<0: n=math.hypot(x,y) or 1; x,y=x/n,y/n   # behind the edge: put it on the edge
            return f'{12+R*x:.2f} {12-R*y:.2f}'
        def line(q):
            o='';on=False
            for v in q:
                if v[2]>=0: o+=('L' if on else 'M')+scr(v)
                on=v[2]>=0
            return o
        lo=[turn+step*i for i in range(int(360/step)+1)]; N=8; g=''
        if fill:
            for j in range(len(lats)-1):
                for i in range(len(lo)-1):
                    a,b,u,v=lats[j],lats[j+1],lo[i],lo[i+1]
                    q=[at(a,u+(v-u)*n/N) for n in range(N+1)]+[at(a+(b-a)*n/N,v) for n in range(N+1)]+[at(b,v-(v-u)*n/N) for n in range(N+1)]+[at(b-(b-a)*n/N,u) for n in range(N+1)]
                    k=round((((u+v)/2+180)%360-180)/step)+2; f={'W':F,'T':T}.get(CELLS[j][k]) if 0<=k<=4 else None
                    if hole and (j,k)==hole[:2]: f=hole[2]
                    if f and max(w[2] for w in q)>.05: g+=p('M'+'L'.join(map(scr,q))+'Z',f)
            # the pattern goes on to the pole: eight wedges in two alternating colors
            for i in range(len(lo)-1):
                u,v=lo[i],lo[i+1]; k=round((((u+v)/2+180)%360-180)/step)
                f={'W':F,'T':T}.get(CELLS[3][k%2])
                q=[at(lats[-1],u+(v-u)*n/N) for n in range(N+1)]+[at(90,0)]
                if f and max(w[2] for w in q[:-1])>.05: g+=p('M'+'L'.join(map(scr,q))+'Z',f)
        d=''.join(line([at(a,n*10) for n in range(-18,19)]) for a in lats[1:])+''.join(line([at(-90+(lats[-1]+90)*n/18,u) for n in range(19)]) for u in lo[:-1])
        d2=''.join(line([at(lats[-1]+(90-lats[-1])*n/8,u) for n in range(9)]) for u in lo[:-1])   # the last stretch to the pole, thinner
        return g+(l(d2,WID[0],K) if WID[0] else '')+l(d,1,K)
    # like Heron's first layers icon: the full globe with its upper right corner peeled back, here in three curved steps
    def flap(start,mid,end,f): return p(f'M{start}{mid}{end}A11.25 11.25 0 0 0 {start}Z',f)+l(f'M{start}{mid}{end}',1,K)
    A['peel']=flap('2.8 5.6','C6.6 4.6 6.2 8.8 8.6 10S16.4 10 ','23.2 11.4','#7CCBEA')+flap('6 2.5','C10 2.2 9.6 5.8 11.6 7S18.4 7.3 ','22.8 8.7','#B9E5F6')+flap('10.4 .87','C13.6 .9 13 3 14.6 4S19.6 4.8 ','21.8 6.5',F)+'<!--c-->'
    # an area lying on the same tilted globe as the raster icons: its corners are latitudes and longitudes,
    # and its edges run straight between them on the map, so they bend with the sphere
    def onglobe(la,lo,R=11.2):
        t,ro=math.radians(TILT[0]),math.radians(ROLL[0]); la,lo=math.radians(la),math.radians(lo)
        x,y,z=math.cos(la)*math.sin(lo),math.sin(la),math.cos(la)*math.cos(lo)
        x,y=x,y*math.cos(t)-z*math.sin(t); x,y=x*math.cos(ro)+y*math.sin(ro),y*math.cos(ro)-x*math.sin(ro)
        return 12+R*x,12-R*y
    ll=[(54, -60), (56, 65), (5, 50), (-6, -12), (9, -38)]
    edge=[onglobe(a+(c_-a)*i/10,b+(d-b)*i/10) for (a,b),(c_,d) in zip(ll,ll[1:]+ll[:1]) for i in range(10)]
    A['vector']='<!--o-->'+p('M'+'L'.join(f'{x:.2f} {y:.2f}' for x,y in edge)+'Z',T)+''.join(f'<rect class="line" x="{round(x-1)-1}" y="{round(y-1)-1}" width="4" height="4" fill="{K}"/><rect class="line" x="{round(x-1)}" y="{round(y-1)}" width="2" height="2" fill="{F}"/>' for x,y in (onglobe(*q) for q in ll))
    A['fill']=globe(hole=(2,2,K))+'<!--c-->'   # one tile without data
    # the copyright sign lies on the tilted globe: a ring and a C around one place, so both get narrower toward the edge
    def around(rad,b0,b1,la0=math.radians(36),lo0=-30):
        q=[]; rd=math.radians(rad)
        for i in range(41):
            b=math.radians(b0+(b1-b0)*i/40); la=math.asin(math.sin(la0)*math.cos(rd)+math.cos(la0)*math.sin(rd)*math.cos(b))
            lo=lo0+math.degrees(math.atan2(math.sin(b)*math.sin(rd)*math.cos(la0),math.cos(rd)-math.sin(la0)*math.sin(la))); q.append(onglobe(math.degrees(la),lo))
        return 'M'+'L'.join(f'{x:.2f} {y:.2f}' for x,y in q)
    A['copy']=l(around(36,0,360)+'Z',1.3)+l(around(16,110,370),1.5)
    # a mesh patch like the one people know from Rhino: an area with inward curved sides and a white outline, filled with triangles;
    # it lies on the tilted globe (x to the right, y up, in degrees around one place)
    def spot(x,y): return onglobe(20+y*1.15,0+x*1.15/math.cos(math.radians(20+y*1.15*.6)))
    cor=[(-10,52),(52,20),(36,-44),(-28,-50),(-54,2)]; rim=[]
    for (a,b),(c_,d) in zip(cor,cor[1:]+cor[:1]):
        mx,my=(a+c_)/2*(1-0.3),(b+d)/2*(1-0.3)   # pull the middle of each side toward the center
        for i in range(12):
            u=i/12; rim.append(((1-u)**2*a+2*u*(1-u)*mx+u*u*c_,(1-u)**2*b+2*u*(1-u)*my+u*u*d))
    def inside(x,y):
        r_=False
        for (a,b),(c_,d) in zip(rim,rim[1:]+rim[:1]):
            if (b>y)!=(d>y) and x<(c_-a)*(y-b)/(d-b)+a: r_=not r_
        return r_
    def cut(q):   # only the part of a line that is inside the area
        o='';on=False
        for v in q:
            i_=inside(*v)
            if i_: X,Y=spot(*v); o+=('L' if on else 'M')+f'{X:.2f} {Y:.2f}'
            on=i_
        return o
    st_=36; net=''
    for n_ in range(-4,5):
        for f_ in (lambda t:(t,2+n_*st_),lambda t:(-4+n_*st_,t),lambda t:(t,t+6+n_*st_)): net+=cut([f_(-60+i*2) for i in range(61)])
    path='M'+'L'.join('%.2f %.2f'%spot(*v) for v in rim)+'Z'
    A['patch']=p(path,T)+f'<path class="line" d="{net}" fill="none" stroke="{K}" stroke-width="1"/>'+l(path,1.4)
    A['raster']=globe()+'<!--c-->'
    # a small pin in the upper left corner: its black line touches both edges, its point stands on the globe
    A['pin']='<!--o-->'+p('M5.25 .75A4.5 4.5 0 0 1 9.75 5.25C9.75 8.45 5.25 12.95 5.25 12.95S.75 8.45 .75 5.25A4.5 4.5 0 0 1 5.25 .75Z')+c(5.25,5.25,1.7,B)
    # each triangle has its own blue: light at the pole, darker with every row, plus a small fixed "random" step
    def tone(row,i,stops=['FFFFFF','8FD6F0','0A8CBC'],amp=0.12):
        u=min(1,max(0,row/5+amp*(((row*37+i*59+5)*7919%101)/50-1)))*(len(stops)-1); k=min(int(u),len(stops)-2); u-=k
        return '#'+''.join('%02X'%round(a+(b-a)*u) for a,b in zip(bytes.fromhex(stops[k]),bytes.fromhex(stops[k+1])))
    # decimate: one net of triangles on the tilted globe, small at the north pole and larger with every ring toward the south
    def net(rings,m,w,up,dn,turn,R=11.2):
        def pt(co,lo):
            t,ro=math.radians(TILT[0]),math.radians(ROLL[0]); la,lo=math.radians(90-co),math.radians(lo)
            x,y,z=math.cos(la)*math.sin(lo),math.sin(la),math.cos(la)*math.cos(lo)
            x,y,z=x,y*math.cos(t)-z*math.sin(t),y*math.sin(t)+z*math.cos(t); return x*math.cos(ro)+y*math.sin(ro),y*math.cos(ro)-x*math.sin(ro),z
        def way(a,b): return [pt(a[0]+(b[0]-a[0])*i/12,a[1]+(b[1]-a[1])*i/12) for i in range(13)]
        def xy(q):
            x,y,z=q
            if z<0: h=math.hypot(x,y) or 1; x,y=x/h,y/h   # behind the edge: put it on the edge
            return f'{12+R*x:.2f} {12-R*y:.2f}'
        o=d='';s=360/m
        for j,(a,b) in enumerate(zip(rings,rings[1:])):
            for i in range(m):
                u=turn+s/2*j+s*i
                for f,t in ((dn,((a,u),(a,u+s),(b,u+s/2))),(up,((a,u),(b,u-s/2),(b,u+s/2)))):
                    q=way(t[0],t[1])+way(t[1],t[2])+way(t[2],t[0])
                    if max(v[2] for v in q)>.05: o+=p('M'+'L'.join(map(xy,q))+'Z',tone(j*2+(f==up),i))
                for g in (way((a,u),(a,u+s)),way((a,u),(b,u-s/2)),way((a,u),(b,u+s/2))):   # every edge once, only on the front
                    g=[v for v in g if v[2]>.12]
                    if len(g)>1: d+='M'+'L'.join(map(xy,g))
        return o+l(d,w,K)
    A['decimate']=net([20, 42, 74, 175],5,1,1,0,46)+'<!--c-->'
    A['slippy']=globe(fill=False)+'<!--c-->'   # only the tile grid: this component gives the tile outlines, no images
    A['topo']=p('M8 .9L3.6 8.4L6.2 7.4L8 9.6L10 7.6L12.2 8.2Z')+p('M17.6 4.4L14.6 7.6L16.4 8.4L18 7.6L19.6 8.8L20.6 8Z')+'<!--c-->'
    A['osm']='<!--o-->'+p('M12.4 17V8L17 3.6L21.6 8V17Z',T)+r(4,2,7,16,'#fff',0)+''.join(r(x,y,2,2,B,0) for x in(5,8) for y in(4,7,10,13))
    # loosely scattered, never touching; some points lie on the edge of the globe or just outside it
    dots=[(4,3.6),(9.2,7.6),(14.2,2.6),(15.6,8.4),(21.8,8),(4.2,11.6),(10,12.6),(6.8,17.4),(3,20.4)]
    more=[(15.4,14),(20.6,14.6),(11.8,18.4),(17.4,19.4)]   # where no mark covers them
    A['cloud']='<!--o-->'+''.join(c(x,y,1.6,T if i%3==1 else F) for i,(x,y) in enumerate(dots))
    A['lasfile']=p('M6.6 4H13.4L17.4 8V19H6.6Z')+p('M13.4 4V8H17.4Z',T)+''.join(c(x,y,1.15,B) for x,y in[(9.4,8.2),(9.4,11.8),(12.8,11.8),(9.4,15.4)])
    A['aoi']=box(12,12,.8)+'<!--o-->'+frame
    A['poi']=box(9.6,13.8,.8)+'<!--o-->'+pinr
    A['move']=box(9,8.2,.6)+l('M16 5V9',2)+p('M12.6 8H19.4L16 11.8Z')+p('M1.5 15.8Q6.5 13 11.8 16.2T22.5 15.8A11.2 11.2 0 0 1 1.5 15.8Z',T)
    A['topoaoi']='<g transform="translate(2.6 3) scale(.8)">'+p('M8 .9L3.6 8.4L6.2 7.4L8 9.6L10 7.6L12.2 8.2Z')+p('M17.6 4.4L14.6 7.6L16.4 8.4L18 7.6L19.6 8.8L20.6 8Z')+'</g><!--c--><!--o-->'+frame
    A['topopoi']=p('M7.5 1.5L3.4 8.5L5.8 7.6L7.6 9.8L9.6 7.8L11.6 8.4Z')+'<!--c--><!--o-->'+pinr
    A['viewport']=globe(R=9.2)+'<!--c--><!--o-->'+dashed   # the raster globe, worked out at the smaller size so the lines stay 1 pixel
    # the one icon with colors other than blue: its component gives the points their real colors
    A['cloudcolor']='<!--o-->'+''.join(c(x,y,1.6,k) for (x,y),k in zip(dots+more,['#E3C08A', '#6CC04A', '#A5E0F5', '#FFD23F', '#fff', '#6CC04A', '#FFD23F', '#A5E0F5', '#E3C08A', '#fff', '#6CC04A', '#E3C08A', '#FFD23F']))
    # clip: the filled points inside the crop mark stay, the empty circles outside are clipped out
    A['cloudclip']='<!--o-->'+''.join(f'<circle class="line" cx="{x}" cy="{y}" r="2.2" fill="#22A7D8" stroke="{K}" stroke-width="1"/>' for x,y in [(12.2, 2.9), (20.8, 3.9), (21.2, 11.4), (2.9, 12.4), (3.6, 20.6), (11.6, 21.2)])+l('M6.5 3V17.5H21M3 6.5H17.5V21',1)+''.join(f'<circle class="line" cx="{x}" cy="{y}" r="1.7" fill="{T if i%3==1 else F}"/>' for i,(x,y) in enumerate([(10, 10), (14.2, 11.4), (10.6, 14.4)]))
    A['pano']=p('M1.6 7.4Q12 11.4 22.4 7.4V16.6Q12 12.6 1.6 16.6Z',T)+c(10.5,6.4,2.7)+p('M6.6 18.4V13.2a3.9 3.9 0 0 1 7.8 0V18.4Z')
    A['assets']=''.join(r(5,y,4,4,f,0)+r(11,y+1,8,2,F,0) for y,f in((5,F),(10,T),(15,D)))
    A['globe']=o(10,10,6.4,1.8)+f'<ellipse cx="10" cy="10" rx="2.8" ry="6.4" {st(1.5)}/>'+l('M3.6 10H16.4',1.5)
    A['axes']=l('M6.5 6V17.5H18',2.2)+p('M3.4 8L6.5 3.4L9.6 8Z')+c(11.6,10.4,1.8,T)
    A['dms']=o(6.4,9,2.4,2)+r(11,6,2,6,F,0)+r(15,6,2,6,F,0)+r(18,6,2,6,F,0)
    A['ct']=c(8.6,8.6,4.7,T)+o(8.6,8.6,4.7,1.5)+l('M4 8.6H13.2M8.6 4V13.2',1.2)+r(12,12,3,3,F,0)+r(16,12,3,3,T,0)+r(12,16,3,3,T,0)+r(16,16,3,3,F,0)+p('M15 6H19L17 9.8Z')
    A['buffer']=r(4.5,4.5,15,15,T,5.5)+r(8,8,8,8,K,0)+r(9,9,6,6,F,0)
    A['hull']=p('M5 9.6L12 4.6L19 9.6L16.6 17.8H7.4Z',T)+l('M5 9.6L12 4.6L19 9.6L16.6 17.8H7.4Z',1.6)+''.join(c(x,y,1.1,K) for x,y in[(8.6,10.4),(12.4,8.4),(15.4,11.2),(10.6,13.4),(14.2,15)])
    A['grid']=l('M6.5 6.5H16.5V16.5H6.5ZM11.5 6.5V16.5M6.5 11.5H16.5',1,T)+''.join(r(x-1.5,y-1.5,3,3,f,0) for x,y,f in[(6.5,6.5,F),(11.5,6.5,T),(16.5,6.5,F),(6.5,11.5,T),(11.5,11.5,F),(16.5,11.5,T),(6.5,16.5,F),(11.5,16.5,T),(16.5,16.5,F)])
    A['warp']='<g transform="translate(1.6 1.6) scale(.87)">'+l('M4.6 5.6Q12 8.4 19.4 4.6M5.6 12Q12 13.8 20 10.4M4.6 19.2Q12 18.4 19.4 18.6M4.6 5.6Q7 12 4.6 19.2M12 7Q13 12 12 18.7M19.4 4.6Q20.8 11 19.4 18.6',1.7)+'</g>'
    A['cube']=''.join(r(x,y,4,4,f,0) for x,y,f in[(7,5,T),(2.6,10,F),(7,10,F),(12,10,F),(17,10,F),(7,15,T)])
    A['equi']=''.join(r(x,y,3,3,f,0) for x,y,f in[(9,2,T),(5,6,F),(9,6,F),(13,6,F),(17,6,F)])+p('M9.4 10H14.6L12 12.8Z')+p('M1 14H23A11.2 11.2 0 0 1 1 14Z',T)+l('M3 18.6Q7.6 14.6 12 17.6T21 17',1.2,K)
    # whole pixels from the middle: line 1, blue 1, outline 1.  24 has no middle column, so the drawing sits half a pixel to the left
    # the two triangles and the mirror line lie on the globe: the line is a meridian, the triangles mirror each other across it.
    # Points are given as the angle along the line and the angle away from it, so the gap beside the line stays even
    def side(path,t=math.radians(35),tu=0,ro=0,R=11.2):
        q=[]
        for (a,b),(c_,d) in zip(path,path[1:]):
            for i in range(17):
                la,of=math.radians(a+(c_-a)*i/16),math.radians(b+(d-b)*i/16)
                x,y,z=math.sin(of),math.cos(of)*math.sin(la),math.cos(of)*math.cos(la); x,z=x*math.cos(tu)+z*math.sin(tu),z*math.cos(tu)-x*math.sin(tu)
                y,z=y*math.cos(t)-z*math.sin(t),y*math.sin(t)+z*math.cos(t); h=math.hypot(x,y)
                if z<0: x,y=x/h,y/h
                q.append((12+R*(x*math.cos(ro)+y*math.sin(ro)),12-R*(y*math.cos(ro)-x*math.sin(ro))))
        return 'M'+'L'.join(f'{x:.2f} {y:.2f}' for x,y in q)
    A['flip']=''.join(f'<path class="line" d="{side([(95,k*12),(35,k*50),(-18,k*62),(-18,k*12),(95,k*12)])}Z" fill="{f}"/>' for k,f in ((-1,F),(1,T)))+''.join(f'<path class="line" d="{side([(95,k*12),(35,k*50),(-18,k*62),(-18,k*12)])}" fill="none" stroke="{K}" stroke-width="0.9" stroke-linejoin="round"/>' for k in(-1,1))+f'<path class="line" d="{side([(35-89,0),(35+89,0)])}" fill="none" stroke="{K}" stroke-width="2"/>'
    A['rotate']=r(5,10,8,8,T,0)+p('M6 17L8.6 13L10 15L10.8 14L12.4 17Z',K)+l('M8.4 5.8C13 4 17.6 6.4 18 11',1.8)+p('M14.8 10.6H21.2L18 14.8Z')
    A['filter']=p('M5.2 6H18.8L14 12V19.4L10 17.4V12Z')+c(17.4,15.6,1.7,T)+c(6.6,15.6,1.7,T)
    A['top']=r(5,11,4,7,T,0)+r(10,4,4,14,F,0)+r(15,8,4,10,D,0)
    A['c2h']=drop(8,9.4,.76,T)+hash_(15.6,14.4,.95)
    A['h2c']=hash_(8.4,9.4,.95)+drop(15.8,14.2,.76,T)
    A['tree']=l('M6.6 7V11H17.4V7M12 5V14',1.8)+c(6.6,7,1.9)+c(12,5.2,1.9)+c(17.4,7,1.9)+p('M8.6 13H15.4L12 16.6Z')+r(6,18.4,12,2,T,0)
    A['center']=p('M5.4 6H12V10.6H18.6V18H5.4Z',T)+l('M5.4 6H12V10.6H18.6V18H5.4Z',1.6)+c(10.4,13.6,2.7,K)+c(10.4,13.6,1.5,F)
    A['skeleton']=p('M5 5H12V12H19V19H5Z',T)+l('M5 5L8.5 8.5L12 5M8.5 8.5V15.5H15.5L19 12M15.5 15.5L19 19M5 19L8.5 15.5L12 12',1.1,F if T==K else K)+l('M5 5H12V12H19V19H5Z',1.6)
    A['brush']='<!--o-->'+c(10.6,13.2,7,T)+p('M4.2 10.8C6.4 7.8 8.6 8.4 9.4 10S13 12 12 14.6S13.4 18 11 20.2A7 7 0 0 1 4.2 10.8Z')+f'<g transform="translate(10.6 14.2) rotate(45)" stroke="{B}" stroke-width=".8"><path d="M0 0C-2.8 -1.8 -2.6 -4.2 -2 -6H2C2.6 -4.2 2.8 -1.8 0 0Z" fill="{F}"/><path d="M-1.7 -6.6L-1.1 -14.6H1.1L1.7 -6.6Z" fill="{F}"/></g>'
    # travel-time areas: each ring has its own uneven edge, reaching far along the fast roads.  Color steps, no lines between them
    def blob(P,f):
        n=len(P); t=.17; d=f'M{P[0][0]:.2f} {P[0][1]:.2f}'
        for j in range(n):
            a,b,c1,e=P[j-1],P[j],P[(j+1)%n],P[(j+2)%n]
            d+=f'C{b[0]+(c1[0]-a[0])*t:.2f} {b[1]+(c1[1]-a[1])*t:.2f} {c1[0]-(e[0]-b[0])*t:.2f} {c1[1]-(e[1]-b[1])*t:.2f} {c1[0]:.2f} {c1[1]:.2f}'
        return p(d+'Z',f)
    A['iso']=blob([(5,5.4),(9,5.6),(11.4,2.4),(15,2.8),(15.6,6),(20.6,7.6),(20.8,11),(17,13),(16,19),(11.6,18),(8.4,21),(5.6,19),(6.4,14.8),(2.6,12.4),(3.2,9)],T)+blob([(7.4,8),(10.4,7.8),(12.4,5),(13.8,8.4),(18,9.6),(15,12.2),(13.6,16),(10.6,15),(8.2,17.6),(8.2,13.4),(5.4,11)],'#0084B4')+blob([(9.4,10),(12,8.6),(13.6,10.8),(12,13),(9.8,12.8)],'#fff')
    return A
def mark(k,disc,sym,edge):
    if not k: return ''
    if k=='C': disc,sym=K,'#fff'
    a=lambda d,w=1.8:f'<path d="{d}" fill="none" stroke="{sym}" stroke-width="{w}" stroke-linecap="round" stroke-linejoin="round"/>'
    to=a('M14 17.5H20.6M17.8 14.6L20.8 17.5L17.8 20.4')
    M={'xy':f'<path d="M14 13.4H16V19H21V21H14Z" fill="{sym}"/><circle cx="19" cy="15.8" r="1.4" fill="{sym}"/>','deg':f'<circle cx="17.5" cy="17.5" r="2.3" fill="none" stroke="{sym}" stroke-width="2"/>','in':a('M17.5 14V20.6M14.6 17.8L17.5 20.8L20.4 17.8'),'out':a('M17.5 21V14.4M14.6 17.2L17.5 14.2L20.4 17.2'),'swap':to,'to':to,'back':a('M21 17.5H14.4M17.2 14.6L14.2 17.5L17.2 20.4'),
       'info':f'<circle cx="17.5" cy="14.4" r="1.2" fill="{sym}"/>'+a('M17.5 17.4V21',2.2),'M':a('M14.6 20.4V14.8L17.5 18.2L20.4 14.8V20.4',1.7),'R':a('M15.4 20.6V14.4H17.8A1.9 1.9 0 0 1 17.8 18.2H15.4M17.6 18.2L19.9 20.6',1.7),'W':a('M13.9 14.4L15.5 20.4L17.5 15.6L19.5 20.4L21.1 14.4',1.5),'G':a('M20.2 15.4A3.3 3.3 0 1 0 20.4 19.4V17.8H18',1.7),'C':a('M20 15.3A3.3 3.3 0 1 0 20 19.7',1.7),'S':a('M19.8 15.1Q19 14.3 17.5 14.3C14.8 14.3 14.8 17.2 17.5 17.5S20.2 20.7 17.5 20.7Q15.9 20.7 15.1 19.8',1.7),'A':a('M14.6 20.6L17.5 14.3L20.4 20.6M15.8 18.6H19.2',1.6),'U':a('M15 14.4V18.2A2.5 2.5 0 0 0 20 18.2V14.4',1.7),'plus':a('M17.5 14V21M14 17.5H21',2),'bolt':f'<path d="M19 12.6L14 18H17L16 22.4L21 17H18Z" fill="{sym}"/>'}
    return f'<circle cx="17.5" cy="17.5" r="6.5" fill="{edge}"/><circle cx="17.5" cy="17.5" r="5.5" fill="{disc}"/>'+M[k]
# the black line: the same shapes once more underneath, all black and 0.75 wider on each side (plain shapes, no SVG filter)
import xml.etree.ElementTree as ET
def outline(sub,w=.75):
    root=ET.fromstring('<g>'+sub+'</g>')
    def walk(e,k):
        m=re.search(r'scale\(([\d.]+)\)',e.get('transform','')); k=k*float(m.group(1)) if m else k
        if e.tag!='g':
            had=float(e.get('stroke-width',0)) if e.get('stroke','none')!='none' else 0
            if e.get('fill')!='none': e.set('fill',K)
            e.set('stroke',K); e.set('stroke-width',f'{had+2*w/k:.2f}'); e.set('stroke-linejoin','round'); e.attrib.pop('fill-opacity',None)
        else:
            for q in('stroke','stroke-width'): e.attrib.pop(q,None)
        for c in list(e):
            if c.get('class')=='line': e.remove(c)   # a thin line gets no outline of its own
            else: walk(c,k)
    walk(root,1); return ''.join(ET.tostring(c,encoding='unicode') for c in root)
n=[0]
GL={}   # globes that are not the full circle: middle and radius
EDGE=[1]   # width of the black line around the circle, 0 = none
# drawings on a shaded sphere: light where the raster globe has its pole (up and to the right), darker at the lower left
FLAT={'raster','slippy','viewport','fill'}   # the raster globes keep their plain blue
SHADE=[(0,'#6FD0F2'),(.45,'#0084B4'),(1,'#00567C')]   # position and color of each step, from the light spot outward
def icon(name,k=None,lite=False,fast=False,black='A'):
    n[0]+=1; g=f'k{n[0]}{black}'; H='#0084B4'
    if black=='A':   # a black line around the white shape and the mark
        F,T=(H,'#A5E0F5') if lite else ('#fff','#A5E0F5')
        sub=art(F,T,K)[name]; under=''
        if '<!--c-->' in sub: under,_,sub=sub.partition('<!--c-->')
        sub,_,over=sub.partition('<!--o-->'); over=outline(over)+over if over else ''
        sub=under+outline(sub)+sub
        m=mark(k,'#fff',K,K); edge=''
        cx,cy,R=GL.get(name,(12,12,(10 if name=='viewport' else 12)-EDGE[0]/2))   # smaller globe inside the dashed square
        pass
    else:            # black as a second tone: the shaded parts and the mark, and a thin edge like today's icons
        F=H if lite else '#fff'
        sub=art(F,K,'#fff' if lite else H)[name]
        m=mark(k,K,'#fff','#fff'); edge=f' stroke="{K}" stroke-width="1"'
    top,bot=('#fff','#fff') if lite else ('#22A7D8',H)
    if lite and black=='A': edge=f' stroke="{H}" stroke-width="1.4"'
    bg=f'<defs><linearGradient id="{g}" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="{top}"/><stop offset=".7" stop-color="{bot}"/></linearGradient></defs>'+(f'<circle cx="{cx}" cy="{cy}" r="{R}" fill="url(#{g})"/>' if EDGE[0] else f'<circle cx="12" cy="12" r="{11.3 if lite else 12}" fill="url(#{g})"{edge}/>')
    if name not in FLAT and not lite and black=='A':
        bg=f'<defs><radialGradient id="{g}" gradientUnits="userSpaceOnUse" cx="16.6" cy="4.1" r="20"><stop offset="0" stop-color="{SHADE[0][1]}"/>'+''.join(f'<stop offset="{a}" stop-color="{b}"/>' for a,b in SHADE[1:])+'</radialGradient></defs>'+bg[bg.index('<circle'):]
    w=EDGE[0]; ridge={'topo':'M.6 13.4L8 .9L13 9.4L17.6 4.4L23.2 11.4A11.5 11.5 0 0 1 .6 13.4Z','topoaoi':'M3.1 13.7L9 3.7L13 10.5L16.7 6.5L21.2 12.1A9.2 9.2 0 0 1 3.1 13.7Z','topopoi':'M.6 13.4L7.5 1.5L13 11L15.4 8.6L23.4 13A11.5 11.5 0 0 1 .6 13.4Z'}.get(name,'')
    if ridge: bg=bg[:bg.index('<circle')]+f'<path d="{ridge}" fill="url(#{g})"/>'
    return f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24">{bg}{sub}'+(f'<circle cx="{cx}" cy="{cy}" r="{R}" fill="none" stroke="{K}" stroke-width="{EDGE[0]}"/>' if not ridge else f'<path d="{ridge}" fill="none" stroke="{K}" stroke-width="1.1" stroke-linejoin="round"/>')+f'{over}{m}</svg>'
S={
'GIS Import | Export':[('Import Vector','vector','in'),('Import Vector Lite','vector','in',1),('Export Vector','vector','out'),('Import Raster','raster','in'),('Import Topo','topo','in'),('Import Topo Lite','topo','in',1),('Import OSM','osm','in'),('Import OSM Lite','osm','in',1)],
'GIS REST':[('Get REST Vector','vector','R'),('Get REST Raster','raster','R'),('Get REST Topography','topo','R'),('Get REST OSM','osm','R'),('Get REST Service Layers','peel','R'),('Get OGC Service Layers','peel','W'),('Get WFS Vector','vector','W'),('Get WMS Raster','raster','W'),('ESRI REST Service Geocode','pin','R'),('ESRI REST Service Reverse Geocode','pin','back')],
'GIS API':[('Slippy Raster','raster','S'),('Slippy Tiles','slippy',''),('Slippy Viewport','viewport',''),('Google Raster','raster','G'),('Google 3D Tiles AOI','aoi','G'),('Google 3D Tiles AOI Async','aoi','bolt'),('Google 3D Tiles POI','poi','G'),('Google 3D Tiles POI Async','poi','bolt'),('Google Street View Panorama','pano','G'),('Cesium Raster','raster','C'),('Cesium 3D Tiles AOI','aoi','C'),('Cesium 3D Tiles POI','poi','C'),('Cesium Topography AOI','topoaoi','C'),('Cesium Topography POI','topopoi','C'),('Cesium Point Cloud','cloud','C'),('Cesium ion Assets','assets',''),('Mapbox Raster','raster','M'),('Mapbox Vector','vector','M'),('Mapbox Topography','topo','M'),('Mapbox Isochrone','iso','M'),('AWS Topography','topo','A'),('Yelp','yelp',''),('Attribution','copy','')],
'GIS Tools':[('Set EarthAnchorPoint','anchor',''),('Set Spatial Reference System','srs',''),('Decimal Degrees to XY','globe','xy'),('XY to Decimal Degrees','axes','deg'),('DMStoDD','dms','to'),('Coordinate Transformation','ct',''),('Gdal Buffer','buffer',''),('Gdal Convex Hull','hull',''),('Gdal Fill No Data','fill',''),('GdalGrid','grid',''),('GdalWarp','warp',''),('GdalTranslate','raster','swap'),('GdalOgr2Ogr','vector','swap'),('Gdal Info','raster','info'),('Ogr Info','vector','info')],
'Point Cloud':[('Import LAZ','cloud','in'),('Import LAZ Lite','cloud','in',1),('Export LAZ','cloud','out'),('Import 3DEP Point Cloud','cloud','U'),('Color Point Cloud','cloudcolor',''),('Las Info','lasfile','info'),('Point Cloud LAS Info','cloud','info'),('Las2Las','lasfile','swap'),('Las2Las Clip','cloudclip','')],
'Utilities':[('Multi Move to Topo','move',''),('Straight Skeleton','skeleton',''),('Color Preview','brush',''),('Multi Mesh Patch','patch',''),('Decimate Topography','decimate',''),('Multi SDiff','sdiff',''),('Visual Center','center',''),('Topiary Flatten','tree',''),('Cubemap From View','cube',''),('Cubemap From View Plus','cube','plus'),('Cubemap To Equirectangular','equi',''),('Flip Image','flip',''),('Rotate Image','rotate',''),('Image Filtered Colors','filter',''),('Image Top Colors','top',''),('Color to Hex','c2h',''),('Hex to Color','h2c',''),('GDAL Details','gear','')]}
def draw(t,black='A'): t=tuple(t)+(0,)*(5-len(t)); return icon(t[1],t[2],bool(t[3]),bool(t[4]),black)
