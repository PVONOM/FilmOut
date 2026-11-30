# FilmOut

FilmOut shows a folder of numbered images on a dedicated monitor, one at a time, so they can be
photographed onto film directly from the screen. In setup mode you give each image a display
time and a non-destructive grade, and see the result live on the output monitor. In run mode the
screen stays black until a trigger arrives (a key, a foot pedal, or a serial command), shows the
image for exactly its display time, and goes black again.

Display time is the exposure. It is counted in whole monitor refreshes and every exposure is
checked against the display's own frame statistics and logged.

It includes the output engine, setup and run modes, grading, the station corrections (flat field
and pixel defects), the triggers, and film stock calibration: each stock you shoot is calibrated
from scanned charts into a portable profile file, and projects choose which stock they're for.

## Requirements

- Windows 10 or 11, with the output monitor connected as its own display (not mirrored).
- The .NET 10 SDK (Visual Studio 2026 includes it; the command line works with the SDK alone).
- A Direct3D 11 graphics card. For an 8K output, at least 4 GB of graphics memory.

## Build and run

```
dotnet build FilmOut.slnx -c Release
dotnet run --project src/FilmOut.App -c Release
```

**This code has not been compiled yet.** It was written without access to a Windows toolchain. The
Direct3D calls in `src/FilmOut.Rendering/Renderer.cs` and `OutputEngine.cs` are written against
Vortice 3.8.2. If the first build reports a name or parameter type that doesn't match (for example
an `int` where Vortice wants a `uint`, or a property where it has a method), it will be there and
the fix is mechanical. The timing-critical DXGI calls go straight to the COM interface
(`DxgiTiming` in `Native.cs`) and don't depend on Vortice's naming.

## Before the first shoot

On the output monitor:

- Use one fixed picture mode and brightness. Turn off dynamic contrast, local dimming, eco modes,
  the ambient light sensor, sharpening and any "enhancement".
- Check the backlight doesn't flicker at your brightness setting (photograph the screen at a fast
  shutter speed and look for banding).

In Windows:

- Settings › Display: HDR off, Night light off, Auto colour management off for this display.
- Notifications: turn on Do not disturb while shooting.
- Graphics driver: set the output display to 10 bits per channel if the monitor supports it, and
  leave the driver's own dithering on.
- Pause Windows Update for the session.

In FilmOut, on the **Station** tab:

1. Choose the panel type. The notes below it are specific to it (for IPS: glow, viewing angle,
   flicker, and 8K connection notes).
2. Start the output on the monitor the camera faces. The refresh rate is measured from the
   display within a few seconds and shown top right.
3. Set the **camera gate**: show the framing chart, then adjust X, Y, width and height until the
   chart's border matches the camera's frame in the viewfinder. Images are fitted into the gate.
4. Optionally build a **flat-field map** and mark **pixel defects** (below).

## Working with a job

A job is a folder of images. Open it with **Open job folder**. Images are ordered by number
(`shot_2` before `shot_10`), and FilmOut warns about gaps or duplicated numbers. Settings are saved
automatically to `filmout.job.json` inside the folder; the images themselves are never changed.

The strip across the top shows the **shortest and longest exposure** in the job (with which image
and how many refreshes), the range in stops and printer points, and the total exposure time. Use
it to set up the camera before running.

**Image tab.** The display time in seconds, with buttons to step it by a stop or a printer point
(about 6%). Steps apply to every selected image. Below the time, FilmOut shows how many refreshes
it rounds to, what that comes to, and how far that is from the time entered. The image grade is
applied on top of the folder grade.

**Folder tab.** Positive or negative output, the encoding of the source files, rotation and flips,
how images fit the gate, the default display time, and the folder grade.

**Grades.** Each grade has three wheels with matching sliders, all applied in ACEScct log space:

- **Offset**: colour balance in stops. Its master slider is brightness. In log space an offset is
  exactly a change of exposure, so it behaves like a printer light.
- **Power**: midtones.
- **Slope**: highlights and contrast in log.

Contrast (about 18% grey) and saturation follow. Drag a wheel to shift colour, hold Shift for fine
control, and double-click a wheel or slider to reset it.

**Output modes** (Folder tab):

- **Film stock profile**: the normal choice once a stock is calibrated. Grade in positive terms;
  the grade describes the scan you want. The profile works out the display values that produce it.
- **Negative, simple print-stock model**: for quick tests before a stock is calibrated. You enter
  the print contrast and density range, and balance colour with printer lights.
- **Positive, unconverted**.
- **Calibration charts**: set automatically on chart jobs. Pixel values go to the screen exactly.

## Film stocks and calibration

Each film stock is calibrated separately and kept in its own **.fostock** file in the library
(`%AppData%\FilmOut\Film stocks`). A job refers to its stock by an ID stored inside the file, not by
file name, so a profile can be renamed, backed up, emailed, or copied to another computer, and jobs
find it as soon as it's imported. Use **Export** and **Import** on the Film stocks tab, or copy the
files directly.

A calibration holds for one combination of stock, lab process, scanner settings, lens and aperture,
and monitor settings. Calibrate again (Duplicate is a quick start) when any of them change. FilmOut
records the station's state with each set of charts and warns on the Folder tab if the display,
gamma or flat-field correction no longer match.

### Calibrating a stock

1. **New**, then fill in what the stock is, and say whether scan files are sRGB, gamma or linear.
2. **Make chart job**. Choose:
   - the chart's **aspect ratio**, as horizontal:vertical (any two numbers, such as `16:9`,
     `1.85:1`, `4:3`, `2.39:1` or `2:3` for portrait; a single number like `2.39` means `2.39:1`);
   - its **horizontal resolution** in pixels (the vertical resolution follows from the aspect
     ratio and is shown as you type);
   - a reference display time (the time you'll usually shoot at), the reciprocity multiples, and
     how many times to shoot each frame.

   Both size settings start from the camera gate (**Match the gate** puts them back). A chart of a
   different shape is fitted inside the gate, and the dialog says how it will sit and at what size
   it's shown. FilmOut writes the chart images and an ordinary job for them. The patch grid adapts
   to the aspect ratio (about 84 slots, with patches as close to square as possible). The main
   frames together cover a 33-step grey wedge, 16-step wedges of each primary, and 210 mixed
   colours, spread evenly in log exposure. Patches are shuffled across frames, and shuffled again
   for each repeat, so screen or lens unevenness can't line up with one kind of patch and a scratch
   or crop can't remove the same patch from every copy. Reciprocity frames repeat the grey wedge at
   other times.
3. Shoot the chart job in run mode, with the station's flat field and defect corrections on as for
   real work. Have the film processed normally.
4. Scan every frame with one fixed set of scanner settings (no auto exposure, auto colour, dust
   removal or sharpening). Keep these settings for every scan you compare with this stock.
5. **Read scans**, choosing all the frame files. FilmOut finds each chart, reads its frame number
   from the code along the bottom (so file order doesn't matter), and measures the middle of every
   patch. Dusty or uneven patches are flagged.

   Scans can be **cropped by up to 8% of the chart's width or height on any side**, unevenly, as
   well as rotated, slightly tilted or mirrored. The chart has six markers set 12% in from its
   edges: one near each corner, plus a key beside the top-left and another beside the bottom-right.
   FilmOut considers every marker-like spot in the scan. It keeps only a set of six whose
   least-squares fit puts every marker where the layout says, so dust, part of a neighbouring frame
   or the edge of a crop can't produce a wrong match. A scan cropped beyond the limit is reported as
   too tightly cropped rather than misread. Patches that fall outside a scan are skipped and
   reported, and the fit uses the rest.

   Charts made before crop tolerance was added keep their original layout, with markers near the
   edges. They still read, but their scans must include the whole chart. Make a new chart job to
   get the crop-tolerant layout.
6. **Fit the profile**. FilmOut fits a model of the whole chain and reports how well it matches the
   scans (mean, 95th percentile and worst ΔE 2000), how much of the colour range the stock can
   reach, and what it found.

### Film grain

Scans of film carry grain: pixel-to-pixel variation that has nothing to do with the colour of an
area and averages away to the eye. Nothing in calibration ever compares single pixels, so grain is
never "corrected":

- **Chart patches** are measured over the middle half of each patch, at about one sample per scan
  pixel (up to 25,600 per patch). Samples are converted to linear light and averaged after
  trimming the most extreme 2% at each end, so dust specks can't pull the result. Averaging linear
  light matches what a projector, a print or the eye integrates. Grain makes the spread of values
  lopsided, so a median or a code-value average sits slightly off the true colour.

  In simulation with heavy, density-dependent grain, this cut the error per patch about fivefold
  in bias and threefold in scatter, compared with the median of a sample of points.

  A patch counts as uneven (dust, a scratch, flare) only if parts of it differ by more than the
  measured grain can explain. The scan report gives the grain level it measured.
- **Flat-field maps** average the whole footprint of every map texel, and can be built from
  several captures at once. Grain differs from frame to frame, so it averages out. The build summary
  estimates how much grain is left in the map, and asks for more captures if it would be visible,
  since it would otherwise print into every frame.
- **Your own images** are compared area by area (below).

### Checking and refining with your own images

Once a stock is fitted, **Make verification job** takes example images (how colour and exposure
should look) and converts each through the profile, as real images are. Each is placed in a frame
with the same markers and frame number as the charts, so scans can be cropped, rotated or loaded in
any order. Shoot the job in run mode, process and scan it like the charts, and **Read verification
scans**.

Each image is divided into tiles about a thirtieth of its shorter side. Only tiles that are flat in
the original are compared, judged a quarter-tile beyond the tile so nothing near an edge counts.
The original's colour for each tile is worked out when the job is made, so the original files
aren't needed afterwards. The scan is averaged over the middle of the same tile with the same
grain-robust method as chart patches, and tiles with dust or scratches are left out.

The report gives ΔE 2000 statistics, any overall shift in lightness or colour, and lightness
differences in shadows, midtones and highlights. FilmOut also writes a **difference map** for each
scan: grey within 1 ΔE, then yellow, orange and red at 2, 3 and 5. A pattern across the frame,
rather than by colour, points to the flat field rather than the profile.

**Apply refinement** corrects the systematic part. The measured differences are spread smoothly
over nearby colours (a Gaussian about 0.08 wide in code values), pulled toward zero where few
areas were measured, and the conversion is aimed that much the other way. Only colours like those
in your images change. Shoot another verification job to confirm the result, and refine again if
needed; each round uses only checks made with the current conversion. **Remove refinements**
returns to the fitted conversion, and a new fit replaces any refinement.

In simulation, a profile that was systematically off by about 0.02 in code values, refined from
grainy scans of one example image, came within 0.003 on the image's own colours. Two scans of the
same image with completely different grain gave corrections that agreed to within about 5% of
their size, so grain barely enters the correction.

### The model

The fit follows the physics of the chain:

```
display code d → light L = d^gamma + glow
               → layer exposure E = M · L            M: which primaries expose which layer
               → x = log10 E + p · log10(t / tref)   p: reciprocity of each layer
               → layer density D = curve(x)          one monotone characteristic curve per layer
               → scan density D' = A · D             A: dye impurities and scanner crosstalk
               → scan code = encode(10^-D')
```

It has about 50 parameters, fitted by Levenberg–Marquardt with a smoothness penalty on the curves.
A second pass leaves out patches that disagree badly with the rest. The model is then inverted for
every point of a 33 × 33 × 33 grid of wanted scan colours to give the display values that produce
each one. That inverse is the conversion used for output, and it's stored in the profile as a
standard `.cube` LUT (Export LUT puts a copy anywhere). Colours a stock can't reach, such as whites
brighter than its base or blacks deeper than its maximum density, go to the nearest colour it can.

Because the conversion is built for the reference time, display time still works as a printer
light: an image timed one stop longer than the reference gets one stop more exposure.

Chart reading was tested on simulated scans cropped unevenly by up to 8% per side, tilted, rotated,
mirrored, on film and digital, with marker-sized dust, at 16:9, 1.85:1, 1:1, 2:3 and 2.39:1. Every
frame number was read correctly and every patch matched to within the simulated scanner noise.
Scans cropped past the limit were all refused instead of misread.

In testing against a simulated monitor, print stock and scanner with realistic crosstalk, grain and
reciprocity failure, the fit recovered the simulated crosstalk and reciprocity closely. Colours
converted through the profile and then through the simulated chain came back within a mean ΔE of
0.3 (95% within 1.6). The same test ignoring crosstalk gave a mean of 4.4.

### The .fostock file

A zip, readable without FilmOut:

| Entry | Contents |
| --- | --- |
| `manifest.json` | Format name and version, the stock's ID and name, when and by which FilmOut it was saved |
| `stock.json` | The stock's details, the calibration sessions (chart designs and station state), the fitted model and the fit report |
| `sessions/*.csv` | Every measured patch: display values, display time, scanned values (area averages) and grain level |
| `verifications/*.csv` | Every compared area of the example images: wanted and measured scan colours |
| `inverse.cube` | The conversion in use as a 3D LUT: wanted scan values in, display values out |
| `inverse-base.cube` | The fitted conversion before refinement (only when refined) |

Because the raw measurements are kept, a future version can refit an old profile with a better
model. Newer FilmOut versions read older files. Older versions refuse files from a newer format
rather than misreading them.

## Flat field

The flat-field map evens out light falloff from the lens and unevenness in the screen, including
soft dust shadows. To build one:

1. On the Station tab, choose **Show flat-field target**. The gate fills with an even field and
   five small black squares (one at each corner, plus one beside the top-left).
2. Photograph it through the taking lens at the aperture you'll shoot at, or expose a frame of the
   film you'll use, process and scan it. Keep the field well above clear film base everywhere,
   corners included.
3. Choose **Build map from a capture**, pick the file, and say how it was captured. Linear raw
   conversions or linear scans give the most accurate map.

FilmOut finds the markers (the capture can be rotated or mirrored) and builds a per-channel gain
map. Brighter areas are dimmed to match the dimmer ones, because a screen can't be made brighter
than full white, so the correction costs some light. The summary says how many stops; lengthen your
times by that much. Rebuild the map whenever the gate, lens, aperture, focus or monitor settings
change. Check a map with **With the current correction, to check it**.

## Pixel defects

Choose **Hunt for defects**, pick a field colour, and look at the output screen with a loupe. Move
the ring with the arrow keys (Shift for 10 pixels, Ctrl for 100) until it's centred on the bad
pixel, choose dead, stuck or weak and which channels, and press **M** or **Mark defect at cursor**.

Film can't resolve single pixels on an 8K screen, so the shader has the eight neighbours of a
defective pixel make up the light it can't give, or hold back the excess of a stuck one. A weak
pixel is first driven harder itself. Compensation is limited where the neighbours are already at
full brightness (for missing light) or black (for excess light).

## Run mode

On the Run tab, choose the image to start at and **Enter run mode**. The setup controls lock, the
output goes black, and the first image is loaded and **armed**. Each trigger then shows the armed
image for its time and goes back to black, and FilmOut prepares the next image. A trigger that
arrives before the next image is armed is ignored and logged, so a double press can't double-expose
a frame. **Abort exposure**, the abort key or `BLACK` cuts an exposure short and re-arms the same
image.

Every exposure goes into `filmout-run-<date>-<time>.csv` in the job folder: requested and measured
refreshes and seconds, the refresh rate, whether the display confirmed it, and the trigger source.
If an exposure's measured length differs from the requested one, the log says so.

To check the timing independently, tape a photodiode to the screen, read it with a
microcontroller, and compare the measured on-times with the log.

### Keyboard triggers

Set the trigger keys on the Run tab (for example `Space, Enter, F13`). They work in run mode
whichever window has focus. USB foot pedals and button boxes that act as keyboards work too.

### Serial protocol

Lines of ASCII text ending in a newline, at the baud rate you choose.

| From the controller | Meaning |
| --- | --- |
| `NEXT` | Show the armed image for its time |
| `GOTO n` | Go to image n (its position in the job) and arm it |
| `BLACK` | Cut the current exposure short; the same image is armed again |
| `STATUS?` | Ask for the current state |
| `PING` | Check the connection |

| From FilmOut | Meaning |
| --- | --- |
| `ARMED n` | Image n is loaded; the screen is black and waiting |
| `ON n` | The first refresh of image n is on the screen |
| `OFF n seconds frames` | The screen is black again; the measured exposure. `UNVERIFIED` is added if the display couldn't confirm it |
| `DONE` | Every image has been shown |
| `STATUS phase n` | Reply to `STATUS?` |
| `PONG` | Reply to `PING` |
| `ERR message` | A command was refused, with the reason |

A typical controller opens the shutter, sends `NEXT`, waits for `OFF`, closes the shutter, advances
the film, waits for `ARMED`, and repeats. Keeping the shutter closed between exposures matters most
on LCDs, whose black still glows. `tools/arduino/FilmOutController` is an example to adapt.

Note that FilmOut asserts DTR when it connects, which resets most Arduino boards.

## Files

| File | Where |
| --- | --- |
| Job settings | `filmout.job.json` in the job folder |
| Run logs | `filmout-run-*.csv` in the job folder |
| Station settings (monitor, gate, defects, triggers, serial) | `%AppData%\FilmOut\station.json` |
| Flat-field maps | `%AppData%\FilmOut\flatfield-*.ffmap` |
| Film stock profiles | `%AppData%\FilmOut\Film stocks\*.fostock` (removed ones go to `Removed`) |
| Chart jobs | `Documents\FilmOut\Charts\` by default |

## How it works

- `FilmOut.Core`: the job and station models, exposure maths, statistics, the flat-field builder,
  the serial protocol and the run log, plus calibration: chart design, rendering and reading
  (`Charts.cs`), the film model and fitter (`FilmModel.cs`), colour maths (`ColorMath.cs`), and
  profiles, the file format and the library (`FilmStock.cs`). No Windows dependencies.
- `FilmOut.Rendering`: the output engine. A dedicated, high-priority thread owns a borderless window
  on the output display and a 10-bit flip-model swap chain with one frame of latency. Each image is
  rendered once by `Shaders/Pipeline.hlsl` into a prepared frame; on every refresh the engine either
  copies that frame to the screen or shows black. Exposures are counted in presents and measured with
  DXGI frame statistics.
- `FilmOut.App`: the WPF control window.

The display pipeline, per output pixel: map to the source image (rotation, flips, fit, offset),
decode to linear light, convert to ACEScct, apply the folder grade then the image grade, convert back
to linear, then convert for output (through the film stock's 3D LUT, the simple negative model, or
not at all; chart pixels skip all of this and go straight to the screen), multiply by the flat-field gain, compensate
pixel defects, encode for the monitor's gamma, and add one step of dither before 10-bit output.

## Not yet done

- A soft-proof preview of the predicted result on the control monitor, including the effect of each
  image's display time.
- Per-roll control strips to correct for lab variation between rolls.
- Automatic defect detection from a high-resolution photo of the screen.
- 32-bit float and EXR/DPX sources (8- and 16-bit TIFF, PNG and JPEG are supported now).
