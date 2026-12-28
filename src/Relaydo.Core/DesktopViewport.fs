namespace Relaydo.Core

open System

/// Shared geometry for drawing, hit testing and normalized desktop input.
type DesktopViewport() =
    let mutable width, height = 0., 0.
    let mutable sourceW, sourceH = 0., 0.
    let mutable zoom = 1.
    let mutable left, top = 0., 0.
    let fit () =
        if sourceW > 0. && sourceH > 0. then min (width/sourceW) (height/sourceH)
        else 0.
    let bound origin extent limit =
        if extent <= limit then (limit-extent)/2.
        else Math.Clamp(origin,limit-extent,0.)

    member _.Zoom = zoom
    member _.Left = left
    member _.Top = top
    member _.Width = sourceW * fit () * zoom
    member _.Height = sourceH * fit () * zoom
    member private this.Position(x,y) =
        left <- bound x this.Width width
        top <- bound y this.Height height

    member this.Resize(w,h,frameWidth,frameHeight) =
        let cx = if this.Width > 0. then (width/2.-left)/this.Width else 0.5
        let cy = if this.Height > 0. then (height/2.-top)/this.Height else 0.5
        width <- w
        height <- h
        sourceW <- frameWidth
        sourceH <- frameHeight
        this.Position(width/2.-cx*this.Width,height/2.-cy*this.Height)

    /// Map the point under the old gesture centre to the new centre.
    member this.Transform(factor, oldX,oldY, newX,newY) =
        let next = Math.Clamp(zoom*factor,1.,10.)
        let ratio = next/zoom
        zoom <- next
        this.Position(newX-(oldX-left)*ratio,newY-(oldY-top)*ratio)

    member this.SetZoom(value) =
        this.Transform(value/zoom, width/2.,height/2.,width/2.,height/2.)

    member this.ActualSize() = if fit () > 0. then this.SetZoom(1. / fit ())

    member this.Contains(x,y) =
        this.Width > 0. && this.Height > 0. &&
        x >= left && x <= left+this.Width && y >= top && y <= top+this.Height

    member this.Map(x,y) =
        let coordinate pos origin size =
            if size <= 0. then 0us
            else uint16 (Math.Round(65535. * Math.Clamp((pos-origin)/size,0.,1.)))
        coordinate x left this.Width, coordinate y top this.Height
