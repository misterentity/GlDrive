"""Build GlDrive's startup animation. Requires numpy. No footage or font files.

The shared resource contains a 256-tile BGRA atlas and 100 frames of
160 x 88 one-byte glyph indices. Both clients use the same 30 Hz clock.
"""
from pathlib import Path
import sys
import numpy as np

W,H,FPS,COUNT=160,88,30,100
# Hand-drawn 5x7 terminal glyphs, one 5-bit value per scanline.
glyphs=[
    (0,0,0,0,0,0,0), (0,0,0,0,0,6,6), (0,6,6,0,6,6,0),
    (0,0,0,31,0,0,0), (0,4,4,31,4,4,0), (0,0,17,10,4,10,17),
    (0,0,15,16,16,16,15), (0,0,14,17,17,17,14), (0,0,17,17,17,19,13),
    (0,0,17,17,21,21,10), (14,17,19,21,25,17,14), (14,17,17,17,17,17,14),
    (14,17,23,21,23,16,15), (10,31,10,10,31,10,10),
    (14,17,17,31,17,17,17), (17,27,21,21,17,17,17)
]
letters={
    '>':(0,16,8,4,8,16,0), '_':(0,0,0,0,0,0,31),
    'G':(14,17,16,23,17,17,15), 'L':(16,16,16,16,16,16,31),
    'D':(30,17,17,17,17,17,30), 'R':(30,17,17,30,20,18,17),
    'I':(31,4,4,4,4,4,31), 'V':(17,17,17,17,17,10,4),
    'E':(31,16,16,30,16,16,31)
}
def atlas():
    tiles=np.zeros((16,16,12,8,4),np.uint8)
    tiles[...,3]=255
    for k,rows in enumerate(glyphs):
        mask=np.zeros((12,8),float)
        for j,row in enumerate(rows):
            for i in range(5):
                mask[j+2,i+1]=bool(row & (16>>i))
        def spread(m):
            return (m*4+sum(np.roll(m,d,a) for a in (0,1) for d in (-1,1)))/8
        glow=spread(spread(mask))
        for ink in range(1,16):
            rgb=np.array((181,137,255) if ink<=10 else (238,232,255))
            level=(ink/10 if ink<=10 else (ink-10)/5)**1.28
            m=mask*.69+glow*1.34+np.mean(mask)*.91
            tiles[ink,k,:,:,:3]=np.minimum(255,m[...,None]*rgb[::-1]*level+.5)
    return tiles.reshape(256,12,8,4)

Y,X=np.mgrid[:H,:W]
x=(X+.5-W/2)/70
y=(Y+.5-H/2)*1.5/70
r=np.hypot(x,y)
theta=np.arctan2(y,x)
noise=np.random.default_rng(221).random((H,W))
def smooth(a,b,t):
    u=np.clip((t-a)/(b-a),0,1)
    return u*u*(3-2*u)

def logo(t):
    pixels=np.zeros((H,W),np.uint8)
    for i,ch in enumerate('>_GLDRIVE'):
        for j,v in enumerate(letters[ch]):
            for b in range(5):
                if v&(16>>b):
                    px=23+i*12+(8 if i>=2 else 0)+b*2
                    py=39+round(j*1.5)
                    pixels[py:39+round((j+1)*1.5),px:px+2]=1 if i<2 else 2
    t0=.06+X*.001
    fade=smooth(t0-.13,t0,t)*(1-smooth(.54,.79,t+noise*.07))
    return np.where(pixels>0,16*np.where(pixels==1,10,15)+np.floor(15*fade),0).astype(np.uint8)

def frame(i):
    t=i/FPS
    if t<.72:
        return logo(t)
    # The upper lid follows a faster arc than the lower lid.
    blink=smooth(1.40,1.52,t)*(1-smooth(1.55,1.72,t))
    open_lid=smooth(.69,.96,t)*(1-smooth(2.93,3.19,t))*(1-blink)
    power=smooth(1.85,2.34,t)
    half=.60*np.maximum(0,1-abs(x)**1.85)**.89
    cy=-.04+.045*x*x+.06*(1-open_lid)
    gap=half*open_lid-abs(y-cy)
    # Rapid eye saccades with short holds, then a return to centre.
    ix=.33*smooth(.98,1.20,t)-.60*smooth(1.53,1.76,t)+.27*smooth(1.84,2.09,t)
    iy=-.15*smooth(.98,1.2,t)+.21*smooth(1.53,1.76,t)-.06*smooth(1.84,2.09,t)
    rad=np.hypot((x-ix)*(1+ix*ix*.34),y-iy)
    scale=.55+.54*power+.04*np.sin(t*5)+.045*smooth(1.25,1.45,t)
    ring=rad/scale
    white=(ring>1)&(power<.74)
    shade=np.clip(.6+gap*.83-.23*x+.04*np.cos(theta*9),.1,1)
    brightness=np.where(white,shade*.82,.86+.10*np.cos(rad*26-t*3)-.18*rad)
    # A dark pupil, fine inner rim and successively expanding rings.
    pupil=.078+.018*np.sin(t*7)+.027*power
    darkness=smooth(pupil-.01,pupil+.009,rad)
    for radius,width in ((.19,.042),(.33,.018),(.45,.019),(.562,.024),(.694,.018),(.823,.018),(.97,.022)):
        wave=power*(radius-.14)*(.51+.10*np.sin(t*8-radius*4))
        darkness*=smooth(width-.009,width+.012,abs(rad-radius-wave))
    darkness=np.where(white,1,darkness)
    field=brightness*darkness*smooth(-.024,.046,gap)*smooth(1.02,.93,abs(x))
    field+=.16*np.exp(-((gap+.057)/.052)**2)*smooth(.96,.34,abs(x))*open_lid
    field+=.36*np.exp(-((y-cy)*95)**2)*(1-open_lid)*smooth(1,.15,abs(x))
    field*=smooth(.68,.80,t)*(1-smooth(3.14,3.28,t))
    # Six rotating beams, orbiting fragments and a travelling pulse.
    a=theta-1.78*(t-2.25)
    ringwave=(t-2.03)*1.35
    rays=np.maximum(np.cos(6*a),0)**7
    burst=1.15*rays*smooth(1.03,.765,r)*(1+.18*np.sin(38*r-t*16))
    orbit=.92*np.maximum(np.cos(13*a+3.6*t),0)**5*np.exp(-((r-.724)/.045)**2)
    halo=.29*np.exp(-((r-ringwave)/.042)**2)
    outside=(burst+orbit+halo)*smooth(.045,-.057,gap)*power*(1-smooth(2.72,3.01,t))
    light=np.maximum(field,outside)*(.93+.09*noise+.04*np.sin(35*y+t*9))
    # A small area of moving specular light reveals the iris texture.
    light+=.11*np.exp(-((x-ix+.22)**2+(y-iy+.18)**2)/.023)*field
    value=np.clip(light*1.20,0,1)
    symbols=np.clip(np.floor(value*12+noise*1.8+.55*np.sin(11*x+8*y-t*4)),1,15)
    lavender=np.clip(np.rint(value*9+noise*1.3),0,10)
    pearl=10+np.clip(np.rint(value*5),1,5)
    ink=np.where(white & (gap>0)&(field>outside),pearl,lavender)
    return np.where(light>.045,ink*16+symbols,0).astype(np.uint8)

def raster(tiles,indices):
    return tiles[indices].transpose(0,2,1,3,4).reshape(H*12,W*8,4)

if __name__=='__main__':
    tiles=atlas()
    data=np.array([frame(i) for i in range(COUNT)])
    for name in sys.argv[1:]:
        path=Path(name)
        if name.endswith('.bgra'):
            with path.open('wb') as out:
                for indices in data:
                    out.write(raster(tiles,indices).tobytes())
        else:
            path.write_bytes(b'GLEYE001'+tiles.tobytes()+data.tobytes())
