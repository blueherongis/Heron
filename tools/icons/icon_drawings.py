# The drawings of Heron's component icons. make_icons.py turns them into SVG and PNG files, see README.md.
#
# The look: tilted tiles and simple shapes in Heron blue with dark blue lines, one subject per icon. Green is only for
# land. Each icon has to be readable at 24 x 24 pixels on Grasshopper's light and its dark background.
#
# Small marks say what a component does with its subject:
#   arrow above the subject   down for import, up for export
#   lower right corner        where the data comes from: a cloud for REST, W for WMS and WFS, G for Google, C for Cesium,
#                             M for Mapbox, 3 for USGS 3DEP. Or an arrow for convert and i for information.
#   lightning bolt            runs in the background (async)
#   pin                       works around a point (POI) instead of in an area (AOI)
#   second copy behind it     runs on several threads
#   white fill                the Lite version
# The letters are plain on purpose: Google and Amazon don't allow their logos here without permission.
#
# The file goes from small to large: colors, basic shapes, marks, subjects, and at the end the list ICONS with the drawing
# and the mark of each component, by tab group. Every shape is a piece of SVG text on a 24 x 24 grid, where x grows to
# the right and y grows down. Shapes that come later in a + b + c cover the earlier ones.
import math

# ---- Colors, with one letter each because every drawing uses them
N='#0A4A6B'                                                   # navy, for the lines
X,M,B,S='#C9ECF9','#6CC6EA','#2A97C9','#0F6E9C'               # Heron blue: extra light, medium light, blue, shade
W='#fff'
GX,GM,GS,CT='#CFEBC0','#8CCB7E','#3F8F5A','#35804F'           # land: extra light, medium, shade, and the contour lines
MK='#1B8CC4'                                                  # marks: readable on a light and on a dark background

# ---- Basic shapes. The first color is the fill, the second one the line
# path, line, rectangle, circle, and the path through a list of points
p=lambda d,f,s=None,w=1,e='':f'<path d="{d}" fill="{f}"'+(f' stroke="{s}" stroke-width="{w}" stroke-linejoin="round" stroke-linecap="round"' if s else '')+e+'/>'
l=lambda d,c=N,w=1,e='':p(d,'none',c,w,e)
r=lambda x,y,w,h,f,s=None,rx=0:f'<rect x="{x}" y="{y}" width="{w}" height="{h}" fill="{f}"'+(f' rx="{rx}"' if rx else '')+(f' stroke="{s}"' if s else '')+'/>'
c=lambda x,y,q,f,s=None,w=1:f'<circle cx="{x}" cy="{y}" r="{q}" fill="{f}"'+(f' stroke="{s}" stroke-width="{w}"' if s else '')+'/>'
q=lambda pts:'M'+'L'.join(f'{a:.2f} {b:.2f}' for a,b in pts)+'Z'
n=[0]; defs=[]   # a number for each gradient and mask, so no two share a name, and the gradients of the icon being drawn
def grad(a,b,x1=0,y1=0,x2=1,y2=1):   # a fill that goes from color a to color b
    n[0]+=1; i=f'g{n[0]}'
    defs.append(f'<linearGradient id="{i}" x1="{x1}" y1="{y1}" x2="{x2}" y2="{y2}"><stop offset="0" stop-color="{a}"/><stop offset="1" stop-color="{b}"/></linearGradient>'); return f'url(#{i})'
def ball():   # a fill that makes a circle look like a ball
    n[0]+=1; i=f'g{n[0]}'
    defs.append(f'<radialGradient id="{i}" cx=".38" cy=".3" r=".75"><stop offset="0" stop-color="#E8F8FE"/><stop offset=".45" stop-color="{M}"/><stop offset="1" stop-color="#0F7FB0"/></radialGradient>'); return f'url(#{i})'

# ---- Marks at the lower right, drawn pixel by pixel so they stay sharp
BITS={'3':['.1111.','11..11','....11','..111.','....11','11..11','.1111.'],
'G':['.1111.','11..11','11....','11.111','11..11','11..11','.1111.'],
'C':['.1111111.','111111111','11.....11','11.......','11.....11','111111111','.1111111.'],
'M':['11.11..11.','1111111111','11..11..11','11..11..11','11..11..11','11..11..11','11..11..11'],'W':['11...11','11...11','11...11','11.1.11','1111111','111.111','11...11'],
'swap':['....1...','....11..','1111111.','11111111','1111111.','....11..','....1...'],'back':['...1....','..11....','.1111111','11111111','.1111111','..11....','...1....'],
'info':['.11.','.11.','....','111.','.11.','.11.','1111'],'plus':['..11..','..11..','111111','111111','..11..','..11..']}
CLOUD='M13.8 22.5A2.3 2.3 0 0 1 13.8 17.9A3.2 3.2 0 0 1 20 16.9A2.8 2.8 0 0 1 20.9 22.5Z'
def mark(k,cut=0):   # cut=1 gives the same mark a little larger, to clear a gap around it
    if k=='R': return p(CLOUD,'#000','#000',3) if cut else p(CLOUD,W,N)
    b=BITS[k]; x=24-len(b[0]); y=23-len(b)
    return (r(x+1,y+1,8,5,'#000') if cut and k=='C' else r(x-1,y-1,8,9,'#000') if cut and k=='3' else '')+''.join(r(x+i-cut,y+j-cut,1+2*cut,1+2*cut,'#000' if cut else MK) for j,u in enumerate(b) for i,v in enumerate(u) if v=='1')
def wrap(b,k=None):   # the finished icon: drawing b, with a gap cut out for mark k
    m=mk=''; n[0]+=1; i=f'm{n[0]}'
    if k: m=f'<mask id="{i}" maskUnits="userSpaceOnUse" x="0" y="0" width="24" height="24">{r(0,0,24,24,W)}{mark(k,1)}</mask>'; mk=mark(k)
    s=f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><defs>{m}{"".join(defs)}</defs><g'+(f' mask="url(#{i})"' if k else '')+f'>{b}</g>{mk}</svg>'; defs.clear(); return s

# ---- Parts that several icons share
AB=lambda:grad('#4DB4E0','#0F7FB0',0,0,1,0)
# the arrows for import and export
down=lambda x=12,y=0:p(f'M{x-1.5} {y+.5}H{x+1.5}V{y+4.5}H{x+3.5}L{x} {y+8}L{x-3.5} {y+4.5}H{x-1.5}Z',AB(),N)
up=lambda x=12,y=0:p(f'M{x-1.5} {y+8.5}H{x+1.5}V{y+4.5}H{x+3.5}L{x} {y+1}L{x-3.5} {y+4.5}H{x-1.5}Z',AB(),N)
# base: the two visible sides of a tile. dia: its top. prism: a box. pin: a map pin
def base(y,h,t,cx=12,w=10.5): return p(f'M{cx-w} {y}V{y+t}L{cx} {y+h+t}V{y+h}Z',M,N)+p(f'M{cx+w} {y}V{y+t}L{cx} {y+h+t}V{y+h}Z',S,N)
dia=lambda y,h,cx=12,w=10.5:f'M{cx} {y-h}L{cx+w} {y}L{cx} {y+h}L{cx-w} {y}Z'
def prism(x,y,w,h,f=(M,S,W)):
    k=w/2; return p(f'M{x-w} {y-k}V{y-k-h}L{x} {y-h}V{y}Z',f[0],N)+p(f'M{x+w} {y-k}V{y-k-h}L{x} {y-h}V{y}Z',f[1],N)+p(f'M{x} {y-h}L{x-w} {y-k-h}L{x} {y-w-h}L{x+w} {y-k-h}Z',f[2],N)
def pin(x=13,y=0,s=1):
    return p(f'M{x} {y+.5}A{4*s} {4*s} 0 0 1 {x+4*s} {y+.5+4*s}C{x+4*s} {y+.5+7.2*s} {x} {y+.5+13.5*s} {x} {y+.5+13.5*s}S{x-4*s} {y+.5+7.2*s} {x-4*s} {y+.5+4*s}A{4*s} {4*s} 0 0 1 {x} {y+.5}Z',AB(),N)+c(x,y+.5+4*s,1.5*s,W)
BOLT=p('M20.5 .8L16.8 6.2H19.3L18 10.4L22.8 4.6H20.2L21.8 .8Z',MK)
def vec(big=1,lite=0):   # an outline with its corner points
    P=[(2.5,8),(10.5,2.5),(21.5,4.5),(20.5,11.5),(7.5,18.5)] if big else [(2.5,14.5),(10,10.5),(20.5,12.5),(20.5,18.5),(10.5,20.5)]
    V=P if big else [P[0],P[2],P[3],P[4]]
    return p(q(P),W if lite else grad(X,B),N)+''.join(r(x-1,y-1,3,3,B if lite else W,N) for x,y in[(math.floor(a)+.5,math.floor(b)+.5) for a,b in V])
def rast(y=9.5,h=7,t=3.5,rows=('BGW','WBD','BWG')):   # an image tile; each letter is the color of a square
    col={'W':W,'B':B,'G':GM,'D':GS,'N':N,'X':X,'M':M}; k=len(rows)
    P=lambda a,b:(12+(a-b)*10.5,y-h+(a+b)*h)
    return base(y,h,t)+''.join(p(q([P(i/k,j/k),P((i+1)/k,j/k),P((i+1)/k,(j+1)/k),P(i/k,(j+1)/k)]),col[rows[j][i]]) for i in range(k) for j in range(k))+p(dia(y,h),'none',N)
# Terrain: the outline of the land and its contour lines, calculated by terrain.py. T1 is the normal one, T2 is taller, for
# icons without an arrow, and T3 is low, for icons with something above it
T1=('M1.50 15.20L2.00 14.86L2.50 14.28L3.00 13.44L3.50 12.47L4.00 11.61L4.50 11.07L5.00 10.57L5.50 10.17L6.00 9.94L6.50 9.91L7.00 10.04L7.50 10.30L8.00 10.67L8.50 11.09L9.00 11.51L9.50 11.89L10.00 12.19L10.50 12.40L11.00 12.48L11.50 12.50L12.00 12.40L12.50 12.19L13.00 11.87L13.50 11.44L14.00 10.89L14.50 10.24L15.00 9.51L15.50 8.76L16.00 8.04L16.50 7.43L17.00 6.99L17.50 6.78L18.00 6.85L18.50 7.28L19.00 7.99L19.50 8.86L20.00 9.79L20.50 11.09L21.00 12.61L21.50 13.92L22.00 14.78L22.50 15.20L12 20.5Z',
    'M21.20 13.24L21.00 13.44L20.79 13.60L20.54 13.80L20.30 13.96L20.10 14.11L19.80 14.29L19.60 14.40L19.30 14.55L19.00 14.70L18.80 14.80L18.50 14.90L18.20 15.02L17.90 15.15L17.60 15.25L17.30 15.36L17.00 15.45L16.70 15.53L16.40 15.61L16.20 15.61L15.80 15.68L15.50 15.73L15.10 15.79L14.89 15.80L14.60 15.81L14.20 15.82L13.80 15.82L13.40 15.80L13.10 15.80L12.90 15.78L12.50 15.73L12.14 15.70L11.80 15.66L11.40 15.61L11.10 15.58L10.70 15.57L10.30 15.53L9.90 15.52L9.60 15.50L9.20 15.45L8.80 15.41L8.50 15.40L8.30 15.38L7.90 15.32L7.60 15.28L7.26 15.20L6.90 15.11L6.60 15.05L6.30 14.95L6.00 14.86L5.70 14.72L5.41 14.60L5.20 14.50L4.90 14.36L4.62 14.20L4.40 14.08L4.12 13.90L3.90 13.72L3.70 13.58L3.50 13.37L3.30 13.14M20.30 10.69L20.20 10.90L20.00 11.16L19.80 11.34L19.60 11.50L19.37 11.70L19.10 11.84L18.83 12.00L18.60 12.14L18.30 12.29L18.00 12.40L17.87 12.40L17.60 12.52L17.30 12.61L16.97 12.70L16.60 12.78L16.30 12.81L16.10 12.84L15.70 12.84L15.30 12.84L14.97 12.80L14.61 12.70L14.36 12.60L14.10 12.45L13.84 12.30L13.62 12.10L13.49 11.90L13.50 11.53L13.62 11.30M8.61 11.21L8.69 11.60L8.52 11.90L8.30 12.07L8.00 12.19L7.70 12.21L7.30 12.21L7.00 12.16L6.63 12.10L6.32 12.00L6.06 11.90L5.80 11.78L5.50 11.62L5.29 11.50L5.07 11.30L4.90 11.08L4.83 10.77')
T2=('M1.50 12.20L2.00 11.83L2.50 11.13L3.00 10.09L3.50 8.86L4.00 7.79L4.50 7.02L5.00 6.29L5.50 5.68L6.00 5.32L6.50 5.26L7.00 5.43L7.50 5.80L8.00 6.31L8.50 6.88L9.00 7.44L9.50 7.92L10.00 8.27L10.50 8.45L11.00 8.45L11.50 8.26L12.00 7.89L12.50 7.34L13.00 6.65L13.50 5.82L14.00 4.90L14.50 3.94L15.00 3.01L15.50 2.18L16.00 1.53L16.50 1.12L17.00 1.00L17.50 1.18L18.00 1.67L18.50 2.43L19.00 3.47L19.50 4.65L20.00 5.91L20.50 7.66L21.00 9.48L21.50 10.90L22.00 11.78L22.50 12.20L12 17.5Z',
    'M21.14 10.04L20.96 10.20L20.70 10.39L20.50 10.54L20.30 10.71L20.00 10.89L19.79 11.00L19.50 11.19L19.29 11.30L19.00 11.45L18.70 11.57L18.45 11.70L18.20 11.81L17.90 11.92L17.60 12.05L17.30 12.16L17.00 12.26L16.70 12.34L16.40 12.43L16.10 12.51L15.70 12.59L15.40 12.65L15.04 12.70L14.70 12.74L14.30 12.79L13.90 12.77L13.50 12.79L13.10 12.78L12.70 12.73L12.40 12.68L12.00 12.62L11.70 12.57L11.30 12.53L11.00 12.48L10.60 12.44L10.20 12.41L10.00 12.40L9.70 12.38L9.30 12.34L8.90 12.30L8.65 12.30L8.40 12.28L8.00 12.25L7.70 12.17L7.30 12.12L7.00 12.02L6.70 11.97L6.40 11.88L6.10 11.75L5.80 11.66L5.50 11.52L5.20 11.42L4.97 11.30L4.70 11.13L4.41 11.00L4.20 10.84L3.96 10.70L3.70 10.51L3.50 10.34L3.30 10.14L3.10 9.90M20.12 6.52L20.00 6.75L19.80 6.99L19.62 7.20L19.40 7.37L19.20 7.53L18.91 7.70L18.70 7.83L18.40 7.97L18.10 8.10L17.90 8.24L17.60 8.32L17.30 8.40L16.99 8.50L16.68 8.60L16.30 8.67L16.00 8.72L15.70 8.80L15.50 8.82L15.30 8.81L14.94 8.80L14.60 8.77L14.30 8.68L14.00 8.58L13.70 8.48L13.40 8.36L13.10 8.21L12.90 8.07L12.70 7.86L12.58 7.60L12.60 7.27M8.72 7.12L8.77 7.50L8.60 7.79L8.40 7.96L8.10 8.09L7.80 8.16L7.40 8.16L7.00 8.13L6.70 8.05L6.40 7.99L6.10 7.85L5.80 7.74L5.54 7.60L5.30 7.45L5.10 7.28L4.90 7.09L4.76 6.80')
T3=('M1.50 15.20L2.00 14.87L2.50 14.38L3.00 13.72L3.50 13.00L4.00 12.39L4.50 12.05L5.00 11.90L5.50 11.83L6.00 11.80L6.50 11.79L7.00 11.77L7.50 11.74L8.00 11.69L8.50 11.64L9.00 11.62L9.50 11.66L10.00 11.76L10.50 11.90L11.00 12.03L11.50 12.05L12.00 11.90L12.50 12.05L13.00 12.02L13.50 11.89L14.00 11.74L14.50 11.63L15.00 11.58L15.50 11.58L16.00 11.59L16.50 11.40L17.00 11.20L17.50 11.07L18.00 11.02L18.50 11.08L19.00 11.25L19.50 11.48L20.00 11.83L20.50 12.52L21.00 13.39L21.50 14.21L22.00 14.83L22.50 15.20L12 20.5Z',
    'M6.92 11.80L7.30 11.85L7.60 11.93L7.90 12.02L8.20 12.12L8.50 12.24L8.80 12.39L9.01 12.50L9.30 12.68L9.50 12.81L9.77 13.00L10.00 13.17L10.20 13.30L10.50 13.47L10.80 13.59L11.10 13.66L11.50 13.68L11.90 13.63L12.20 13.55L12.50 13.44L12.79 13.30L13.00 13.18L13.30 13.00L13.50 12.88L13.78 12.70L14.00 12.57L14.30 12.40L14.50 12.29L14.80 12.14L15.10 12.01L15.40 11.91L15.62 11.80L15.90 11.63M20.93 13.33L20.76 13.50L20.55 13.70L20.30 13.90L20.10 14.03L19.83 14.20L19.60 14.36L19.34 14.50L19.10 14.62L18.80 14.78L18.54 14.90L18.30 15.02L18.00 15.13L17.70 15.25L17.40 15.35L17.10 15.45L16.80 15.54L16.49 15.60L16.10 15.69L15.80 15.76L15.46 15.80L15.10 15.85L14.70 15.88L14.40 15.91L14.00 15.93L13.60 15.93L13.20 15.93L12.90 15.89L12.50 15.83L12.20 15.79L11.80 15.71L11.50 15.66L11.19 15.60L10.80 15.54L10.50 15.49L10.10 15.46L9.70 15.42L9.35 15.40L9.17 15.40L8.80 15.37L8.40 15.33L8.10 15.29L7.70 15.25L7.40 15.18L7.01 15.10L6.70 15.04L6.40 14.95L6.10 14.84L5.80 14.73L5.50 14.62L5.24 14.50L5.00 14.37L4.70 14.22L4.50 14.10L4.20 13.90L4.00 13.74L3.80 13.57L3.60 13.37L3.40 13.10')
def topo(t=T1,ys=15.2,h=5.3,lite=0): return base(ys,h,3)+p(t[0],W if lite else grad(GX,GM),N)+l(t[1],B if lite else CT,1.1)
T_=lambda:topo(T2,12.2)
def osm(lite=0,dy=0,tall=7):   # two buildings on a piece of land
    f=(X,M,W) if lite else (M,S,W); y=17.5+dy
    return base(y,5,1.5)+p(dia(y,5),W if lite else grad(GX,GM),N)+prism(6,18.5+dy,3.5,3+(tall-7)/2,f)+prism(18,18.5+dy,3.5,tall,f)
tile=lambda y,t:p(dia(y,5),t,N)
layers=lambda:tile(16.5,S)+tile(11.5,grad(M,B))+tile(6.5,grad(W,X))
def ground(y=14.5,h=6.5):   # land in four squares, because 3D Tiles come in tiles
    C=lambda a,b:(12+(a-b)*10.5,y-h+(a+b)*h)
    return ''.join(p(q([C(a/2,b/2),C((a+1)/2,b/2),C((a+1)/2,(b+1)/2),C(a/2,(b+1)/2)]),f) for a,b,f in((0,0,GM),(1,0,GX),(0,1,GX),(1,1,GM)))+l(f'M6.75 {y-h/2}L17.25 {y+h/2}M17.25 {y-h/2}L6.75 {y+h/2}',N,.9)+p(dia(y,h),'none',N)
aoi=lambda:ground()+prism(12,14,4.5,6.5)
poi=lambda:ground()+prism(6.5,16.5,3.5,4)+pin()
# the points of the point clouds: x, y and color
SD='#1679AC'
PTS=[(2.5,15.5,M),(6.5,13.5,M),(17.5,12.5,M),(21.5,15.5,M),(7.5,17.5,B),(12.5,15.5,B),(17.5,17.5,B),(4,20,SD),(12.5,20.5,SD),(20,21,SD)]
PT2=[(4.5,7.5,M),(9.5,4.5,M),(15.5,3.5,M),(20.5,6.5,M),(2.5,12.5,B),(8.5,10.5,B),(14.5,9.5,B),(20.5,11.5,B),(5.5,16.5,SD),(11.5,15.5,SD),(17.5,15.5,SD),(9.5,20.5,SD),(3.5,20.5,SD),(15.5,20.5,SD)]
cl=lambda:dots([t for t in PT2 if not(t[0]>13 and t[1]>13)])
dots=lambda P=PT2,rr=1.6:''.join(c(x,y,rr,f) for x,y,f in P)
def globe(x=12,y=12,R=10.5): return c(x,y,R,ball(),N)+f'<ellipse cx="{x}" cy="{y}" rx="{R*.43:.2f}" ry="{R}" fill="none" stroke="{N}"/>'+l(f'M{x-R} {y}H{x+R}')
# tiny letters, 3 x 5 pixels, for the white text blocks
L3={'A':['.1.','1.1','111','1.1','1.1'],'W':['1.1','1.1','111','111','1.1'],'S':['111','1..','111','..1','111'],'R':['11.','1.1','11.','1.1','1.1'],'D':['11.','1.1','1.1','1.1','11.'],'M':['1.1','111','111','1.1','1.1']}
def block(t,x,y): return r(x+.5,y+.5,4*len(t)+2,8,W,N)+''.join(r(x+2+4*k+i,y+2+j,1,1,N) for k,ch in enumerate(t) for j,u in enumerate(L3[ch]) for i,v in enumerate(u) if v=='1')
def doc(): return p('M4.5 1.5H13.5L18.5 6.5V21.5H4.5Z',grad(W,X),N)+p('M13.5 1.5V6.5H18.5Z',M,N)+''.join(r(x,y,2,2,f) for x,y,f in[(7,9,B),(11,8,M),(14,11,B),(7,13,S),(11,12,B),(8,17,B),(12,16,S)])
def pic(x,y,w,h): return r(x,y,w,h,grad(W,M,0,0,0,1),N)+p(f'M{x+.5} {y+h-.5}V{y+h*.72}L{x+w*.33} {y+h*.42}L{x+w*.55} {y+h*.66}L{x+w*.72} {y+h*.5}L{x+w-.5} {y+h*.76}V{y+h-.5}Z',GM)+r(x,y,w,h,'none',N)
def cross(x,y,s):   # a cube folded open
    return ''.join(r(x+i*s,y+j*s,s,s,f,N) for i,j,f in[(1,0,X),(0,1,M),(1,1,W),(2,1,M),(3,1,B),(1,2,S)])
drop=lambda x,y:p(f'M{x} {y}C{x+1} {y+3} {x+4.5} {y+5} {x+4.5} {y+8}A4.5 4.5 0 0 1 {x-4.5} {y+8}C{x-4.5} {y+5} {x-1} {y+3} {x} {y}Z',grad(M,S),N)
hsh=lambda x,y:l(f'M{x+3} {y}V{y+10}M{x+7} {y}V{y+10}M{x} {y+3}H{x+10}M{x} {y+7}H{x+10}',MK,2)
ELL='M2.5 3.5H12.5V9.5H21.5V20.5H2.5Z'
def axes(x,y,s=1): return l(f'M{x} {y}V{y+13*s}H{x+13*s}',N,3.4)+p(f'M{x-3} {y+1}L{x} {y-3}L{x+3} {y+1}Z',B,N)+p(f'M{x+13*s-1} {y+13*s-3}L{x+13*s+3} {y+13*s}L{x+13*s-1} {y+13*s+3}Z',B,N)+l(f'M{x} {y+1}V{y+13*s}H{x+13*s-1}',M,1.4)
def gear():
    P=[]
    for k in range(8):
        for d,R in((-.27,7.6),(-.17,10.7),(.17,10.7),(.27,7.6)): a=k*math.pi/4+d; P.append((12+R*math.cos(a),12+R*math.sin(a)))
    return p(q(P),grad(M,S),N)+c(12,12,3.5,W,N)

# ---- Subjects that only one icon uses
def decimate():   # the terrain with a few large flat triangles
    V=dict(L=(1.5,15.2),p=(6,7.5),v=(11,11),q=(17,2.5),R=(22.5,15.2),F=(12,20.5),m=(8,15),n=(15.5,14)); t=lambda k:'M'+'L'.join(f'{V[a][0]} {V[a][1]}' for a in k)
    tr=[('Lpm',GX),('pvm',GM),('vnm',GX),('vqn',W),('qRn',GM),('RFn',GS),('nFm',GM),('mFL',GM)]
    return base(15.2,5.3,3)+''.join(p(t(a)+'Z',f) for a,f in tr)+''.join(l(t(a),N,.9) for a in('pm','vm','mn','vn','qn','nR','nF','mF','mL'))+p(t('LpvqRF')+'Z','none',N)
def patch():   # a patch of triangles, with a second one behind it
    V=dict(a=(2.5,6),b=(9,3),d=(15,6),e=(21.5,2.5),f=(1.5,13.5),g=(8.5,10.5),h=(15.5,13.5),i=(22.5,10.5),j=(4,21),k=(11.5,18),m=(20,21.5))
    F={z:(1.5+(x-1.5)*.78,22.5-(21.5-y)*.78) for z,(x,y) in V.items()}; R={z:(x+4.8,y-6) for z,(x,y) in F.items()}   # front and rear
    t=lambda Q,s:'M'+'L'.join(f'{Q[z][0]:.2f} {Q[z][1]:.2f}' for z in s); rim='abdeimkjf'
    tr=[('abg',X),('agf',M),('bdg',W),('dhg',X),('deh',M),('eih',B),('fgj',B),('gkj',M),('ghk',B),('hmk',S),('him',B)]
    o=p(t(R,rim)+'Z',X,N,1.1)+''.join(l(t(R,z),S,.9) for z in('bg','dg','dh','eh','hi'))+p(t(R,rim)+'Z','none',N,1.1)
    return o+''.join(p(t(F,z)+'Z',u) for z,u in tr)+''.join(l(t(F,z),N,.7) for z in('ag','dg','dh','gh','hi','gj','hk'))+p(t(F,rim)+'Z','none',N,1.1)
def pano():   # a curved panorama with a person in front
    return p('M1.5 3.5Q12 8 22.5 3.5V15.5Q12 11.5 1.5 15.5Z',grad(W,M,0,0,0,1),N)+p('M2 12.2Q6.5 9.3 10 10.6T22 9.5V15Q12 11 2 15Z',GM)+p('M1.5 3.5Q12 8 22.5 3.5V15.5Q12 11.5 1.5 15.5Z','none',N)+p('M6.5 22.5V16.5A3 3 0 0 1 12.5 16.5V22.5Z',B,N)+c(9.5,11,2.5,W,N)
def sgrid(warp=0):   # a tilted sheet of cells, straight or bent
    def P(a,b): return (12+(a-b)*10.5,2.5+(a+b)*8.5+(2.6*math.sin((a-.1)*5.2)*(1-.3*b) if warp else 0)+(2 if warp else 0))
    pa=lambda f:'M'+'L'.join('%.2f %.2f'%f(i/12) for i in range(13))
    e=[P(i/12,0) for i in range(13)]+[P(1,i/12) for i in range(13)]+[P(1-i/12,1) for i in range(13)]+[P(0,1-i/12) for i in range(13)]
    return P,p(q(e),grad(W,M),N)+''.join(l(pa(lambda t,k=k:P(t,k/3)),B,1)+l(pa(lambda t,k=k:P(k/3,t)),B,1) for k in(1,2))+p(q(e),'none',N)
def nine(cols,lift={},y0=9,dy=2.67,t=1.6,w=3.3,h=2.2):   # nine loose tiles at the angle of Slippy Tiles; lifted ones are still falling into place
    o=''
    for d in range(5):
        for i in range(3):
            k=d-i
            if 0<=k<3:
                x,y=12+(i-k)*4,y0+d*dy-lift.get((i,k),0); f=cols[k][i]
                o+=p(f'M{x-w} {y}V{y+t}L{x} {y+h+t}V{y+h}Z',B,N,.6)+p(f'M{x+w} {y}V{y+t}L{x} {y+h+t}V{y+h}Z',S,N,.6)+p(dia(y,h,x,w),f,N,.6)
    return o
LIFT={(0,0):6,(1,0):5,(0,1):2.5}   # which tiles are lifted, and how far
def cube():   # points inside a see-through cube
    t,rt,f,lf=(11.5,.7),(21.5,5.7),(11.5,10.7),(1.5,5.7); dn=lambda a:(a[0],a[1]+12.5)
    e=[(t,lf),(t,rt),(lf,dn(lf)),(rt,dn(rt)),(dn(lf),dn(f)),(dn(rt),dn(f)),(lf,f),(rt,f),(f,dn(f))]
    P=[(12.5,5),(6.5,8.8),(16.8,8.5),(10.5,12),(4.7,13.5),(15.2,13.3),(8,17.3),(13.6,18)]
    return dots([(x,y,M) for x,y in P])+''.join(f'<path d="M{a[0]} {a[1]}L{b[0]} {b[1]}" fill="none" stroke="{S}"/>' for a,b in e)
def sdiff():   # a square with a circle cut out of it, and the same once more behind it
    sq=lambda f:p('M1.5 6.5H12.5V12A5.5 5.5 0 0 0 7 17.5H1.5Z',f,N)
    ci=lambda w:f'<circle cx="12.5" cy="17.5" r="5.5" fill="none" stroke="{MK}" stroke-width="{w}" stroke-dasharray="2 1.84"/>'
    m='<mask id="behind" maskUnits="userSpaceOnUse" x="-9" y="-9" width="50" height="50"><rect x="-9" y="-9" width="50" height="50" fill="#fff"/><g transform="translate(-4 4)"><rect x="1" y="6" width="12" height="12" fill="#000"/><circle cx="12.5" cy="17.5" r="6.1" fill="#000"/></g></mask>'
    return m+'<g transform="translate(4 -4)"><g mask="url(#behind)">'+sq(grad(B,S))+ci(1.1)+'</g></g>'+sq(grad(X,B))+ci(1.3)
def skel():
    return p(ELL,grad(X,M),N)+l('M2.5 3.5L7.5 8.5V15L2.5 20.5M7.5 8.5L12.5 3.5M7.5 15H16L21.5 20.5M16 15L21.5 9.5M12.5 9.5L7.5 15',S,1.2)+p(ELL,'none',N)
def topiary(n=3,m=3,R=7.3,cy=8.8,span=250,rr=1.7,hub=12.8,r1=3.6):   # a round topiary cut through the middle: even branching, one leaf at each tip
    pol=lambda a,q_:(12+q_*math.sin(math.radians(a)),cy-q_*math.cos(math.radians(a))); br=l(f'M12 22.8V{hub}',B,2); lf=''; K=n*m
    for i in range(n):
        g=[-span/2+span*(i*m+j)/(K-1) for j in range(m)]; x,y=pol(sum(g)/m,r1); br+=l(f'M12 {hub}L{x:.2f} {y:.2f}',B,1.5)
        for a in g: u,w=pol(a,R); br+=l(f'M{x:.2f} {y:.2f}L{u:.2f} {w:.2f}',B,1.2); lf+=c(round(u,2),round(w,2),rr,X,S,.8)
    return br+lf+p('M7.5 19.5H16.5V21H15.8L15 23.5H9L8.2 21H7.5Z',B,N)
def ggrid():
    P,s=sgrid(); return s+''.join(c(*P(a/3,b/3),1.5,S) for a in range(4) for b in range(4))
spot=lambda:base(16,5.5,1.5)+p(dia(16,5.5),grad(GX,GM),N)+pin(12,.5,1.15)

# ---- The list: name of the component, its drawing and its mark, by tab group
ICONS={
'GIS Import | Export':[
  ('Import Vector',lambda:vec(0)+down(),''),
  ('Import Vector Lite',lambda:vec(0,1)+down(),''),
  ('Export Vector',lambda:vec(0)+up(),''),
  ('Import Raster',lambda:rast(14.5,5.5,2.5)+down(),''),
  ('Import Topo',lambda:topo()+down(),''),
  ('Import Topo Lite',lambda:topo(lite=1)+down(),''),
  ('Import OSM',lambda:osm()+down(),''),
  ('Import OSM Lite',lambda:osm(1)+down(),''),
],
'GIS REST':[
  ('Get REST Vector',vec,'R'),
  ('Get REST Raster',rast,'R'),
  ('Get REST Topography',T_,'R'),
  ('Get REST OSM',lambda:osm(dy=-2,tall=10),'R'),
  ('Get REST Service Layers',layers,'R'),
  ('Get OGC Service Layers',layers,'W'),
  ('Get WFS Vector',vec,'W'),
  ('Get WMS Raster',rast,'W'),
  ('ESRI REST Service Geocode',spot,'R'),
  ('ESRI REST Service Reverse Geocode',spot,'back'),
],
'GIS API':[
  ('Slippy Raster',lambda:nine([(B,GM,W),(W,B,GS),(B,W,GM)],LIFT),''),
  ('Slippy Tiles',lambda:nine([(X,X,X)]*3,y0=4.2,dy=3.5,t=1,w=3,h=2),''),
  ('Slippy Viewport',lambda:f'<g transform="translate(3.6 4.2) scale(.7)">{rast()}</g>'+''.join(l(d,MK,2) for d in('M1 5V1H5M19 1H23V5M23 19V23H19M5 23H1V19','M10 1H14M10 23H14M1 10V14M23 10V14')),''),
  ('Google Raster',rast,'G'),
  ('Google 3D Tiles AOI',aoi,'G'),
  ('Google 3D Tiles AOI Async',lambda:aoi()+BOLT,'G'),
  ('Google 3D Tiles POI',poi,'G'),
  ('Google 3D Tiles POI Async',lambda:poi()+BOLT,'G'),
  ('Google Street View Panorama',pano,'G'),
  ('Cesium Raster',rast,'C'),
  ('Cesium 3D Tiles AOI',aoi,'C'),
  ('Cesium 3D Tiles POI',poi,'C'),
  ('Cesium Topography AOI',T_,'C'),
  ('Cesium Topography POI',lambda:topo(T3,15.2)+pin(12,.5),'C'),
  ('Cesium Point Cloud',cl,'C'),
  ('Cesium ion Assets',lambda:r(1.5,1.5,19,18,grad(W,X),N)+''.join(r(4,y,4,4,f)+r(10,y+1,w,2,B) for y,f,w in((3,M,8),(8,B,8),(13,S,3))),'C'),
  ('Mapbox Raster',rast,'M'),
  ('Mapbox Vector',vec,'M'),
  ('Mapbox Topography',T_,'M'),
  ('Mapbox Isochrone',lambda:p('M12 1.5C15 1.5 14.5 4.5 17.5 5S22.5 7 21.5 10.5S18 14 18.5 17S13.5 21 11 18.5S5.5 20 3.5 17S4.5 12.5 2.5 9.5S4.5 4.5 7.5 5S9 1.5 12 1.5Z',X,N)+p('M12 5.5C14 5.5 14 7.5 16 8S18 10 16.5 11.5S15 15.5 12.5 14.5S8 15.5 7.5 13S5.5 10 7 8.5S10 5.5 12 5.5Z',M)+c(11.7,10.3,2.2,S),'M'),
  ('AWS Topography',lambda:T_()+block('AWS',9,15),''),
  ('Yelp',lambda:p('M12 1.5A7 7 0 0 1 19 8.5C19 13.5 14.5 17.5 12 22.5C9.5 17.5 5 13.5 5 8.5A7 7 0 0 1 12 1.5Z',AB(),N)+c(12,8.5,3,W),''),
  ('Attribution',lambda:c(12,12,7.6,X,N)+l('M14.8 9.9A3.5 3.5 0 1 0 14.8 14.1',S,2.2),''),
],
'GIS Tools':[
  ('Set EarthAnchorPoint',lambda:l('M12 7V20.5M7.5 9.5H16.5M3.5 14Q4.5 20.5 12 20.5T20.5 14',N,4.2)+c(12,4.2,2.6,W,N,1)+p('M1.3 16L3.6 11.3L7 15.2ZM22.7 16L20.4 11.3L17 15.2Z',N,N,1.4)+l('M12 7.4V20.5M7.5 9.5H16.5M3.7 14Q4.7 20.5 12 20.5T20.3 14',M,1.9)+p('M2.3 15L3.7 12.6L5.6 14.8ZM21.7 15L20.3 12.6L18.4 14.8Z',M),''),
  ('Set Spatial Reference System',lambda:globe()+block('SRS',9,15),''),
  ('Decimal Degrees to XY',lambda:globe(9,9,7.5)+r(12.5,12.5,11,11,W,N)+r(15,14,2,8,B)+r(15,20,7,2,B)+r(19,15,2,2,S),''),
  ('XY to Decimal Degrees',lambda:axes(4,4)+r(9,7,3,3,S)+c(17.5,7.5,5,W,N)+c(17.5,7.5,4.99,ball(),N)+l('M12.5 7.5H22.5M17.5 2.5V12.5',N,.9),''),
  ('DMStoDD',lambda:block('DMS',5,0)+p('M10.5 10H13.5V12H15.5L12 15L8.5 12H10.5Z',MK)+block('DD',7,15),''),
  ('Coordinate Transformation',lambda:globe(7.5,7.5,6)+p(dia(17.5,5,16,7.5),X,N)+l('M12.25 15L19.75 20M19.75 15L12.25 20',B,1)+p(dia(17.5,5,16,7.5),'none',N)+l('M16 3.5Q20 4 20 8.5',MK,1.8)+p('M17 8L20 12L23 8Z',MK),''),
  ('Gdal Buffer',lambda:p('M7 2.5H17A4.5 4.5 0 0 1 21.5 7V17A4.5 4.5 0 0 1 17 21.5H7A4.5 4.5 0 0 1 2.5 17V7A4.5 4.5 0 0 1 7 2.5Z',X,B,1.4)+r(7.5,7.5,9,9,grad(M,S),N),''),
  ('Gdal Convex Hull',lambda:p('M12 1.5L22 9L18.5 20.5H5.5L2 9Z',X,N)+''.join(c(x,y,1.6,f) for x,y,f in[(12,6,B),(7,10,M),(17,9.5,B),(12,13,S),(7.5,17,B),(16,16.5,S)]),''),
  ('Gdal Fill No Data',lambda:rast(rows=('BXW','XNM','BWB')),''),
  ('GdalGrid',ggrid,''),
  ('GdalWarp',lambda:sgrid(1)[1],''),
  ('GdalTranslate',rast,'swap'),
  ('GdalOgr2Ogr',vec,'swap'),
  ('Gdal Info',rast,'info'),
  ('Ogr Info',vec,'info'),
],
'Point Cloud':[
  ('Import LAZ',lambda:dots(PTS,1.5)+down(),''),
  ('Import LAZ Lite',lambda:''.join(c(x,y,1.3,W,B,1) for x,y,f in PTS)+down(),''),
  ('Export LAZ',lambda:dots(PTS,1.5)+up(),''),
  ('Import 3DEP Point Cloud',cube,'3'),
  ('Color Point Cloud',lambda:dots([(x,y,f) for (x,y,_),f in zip(PT2+[(21,20,0)],['#F2B632',GM,M,'#D9A066',GS,'#F2B632',B,GM,'#D9A066',B,'#F2B632',GM,M,GS,'#D9A066'])],1.8),''),
  ('Las Info',doc,'info'),
  ('Point Cloud LAS Info',cl,'info'),
  ('Las2Las',doc,'swap'),
  ('Las2Las Clip',lambda:''.join(c(x,y,1.3,M) for x,y in[(2,2),(12,2),(21,3),(2,10),(22,12),(2.5,21),(12,22),(21.5,21.5)])+r(5.5,5.5,13,13,X)+''.join(c(x,y,1.6,S) for x,y in[(9,9),(14.5,9),(11.5,12.5),(15.5,14.5),(9,15.5)])+l('M5.5 2V18.5H22M2 5.5H18.5V22',N,1.3),''),
],
'Utilities':[
  ('Multi Move to Topo',lambda:topo(T3)+prism(7,11.5,4,4.5)+p('M15.5 1H18.5V6H21L17 10.5L13 6H15.5Z',AB(),N),''),
  ('Straight Skeleton',skel,''),
  ('Color Preview',lambda:prism(9,22.5,7.5,7.5,(M,S,B))+p('M20.8 1.2L22 2.4L14.3 10L12 7.7Z',X,N)+p('M11.8 7.5L14.5 10.2C14.3 12.6 10.8 13.2 7.3 12.1C9.6 11.2 9.1 8.5 11.8 7.5Z',W,N),''),
  ('Multi Mesh Patch',patch,''),
  ('Decimate Topography',decimate,''),
  ('Multi SDiff',sdiff,''),
  ('Visual Center',lambda:p(ELL,grad(X,M),N)+c(8.5,13.5,3.2,W,N)+c(8.5,13.5,1.3,S),''),
  ('Topiary Flatten',topiary,''),
  ('Cubemap From View',lambda:cross(2.5,4.5,5),''),
  ('Cubemap From View Plus',lambda:cross(1.5,2.5,5),'plus'),
  ('Cubemap To Equirectangular',lambda:cross(5.5,.5,3)+p('M10.7 10.5H13.3V11.2H15L12 13.3L9 11.2H10.7Z',MK)+pic(1.5,14.5,21,8),''),
  ('Flip Image',lambda:p('M9.5 3.5V20.5H1.5Z',B,N)+p('M14.5 3.5V20.5H22.5Z',X,N)+''.join(r(11,y,2,3,MK) for y in(1,6,11,16,21)),''),
  ('Rotate Image',lambda:pic(2.5,9.5,13,12)+l('M9 4.5Q17.5 2.5 19.3 11',N,3.6)+p('M15.5 10.5H23L19.3 15.5Z',B,N)+l('M9 4.5Q17.3 2.8 19.2 11',M,1.6),''),
  ('Image Filtered Colors',lambda:r(3.5,1.5,4,4,M,N)+r(10.5,1.5,4,4,S,N)+r(17.5,1.5,4,4,X,N)+p('M2.5 7.5H21.5L14.5 14.5V22.5L9.5 19.5V14.5Z',grad(X,B,0,0,1,0),N),''),
  ('Image Top Colors',lambda:r(2.5,11.5,6,10,M,N)+r(15.5,14.5,6,7,X,N)+r(8.5,3.5,7,18,grad(B,S,0,0,0,1),N),''),
  ('Color to Hex',lambda:drop(7,1.5)+hsh(13,13),''),
  ('Hex to Color',lambda:hsh(1,1)+drop(17,9.5),''),
  ('GDAL Details',gear,''),
],
}
def draw(t): return wrap(t[1](),t[2])
