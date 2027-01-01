// Permission is hereby granted, free of charge, to any person obtaining
// a copy of this software and associated documentation files (the
// "Software"), to deal in the Software without restriction, including
// without limitation the rights to use, copy, modify, merge, publish,
// distribute, sublicense, and/or sell copies of the Software, and to
// permit persons to whom the Software is furnished to do so, subject to
// the following conditions:
// 
// The above copyright notice and this permission notice shall be
// included in all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
// EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
// MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
// NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE
// LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
// OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION
// WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
//
// Copyright (c) 2005-2006 Novell, Inc. (http://www.novell.com)
//
// Authors:
//	Peter Bartok	(pbartok@novell.com)
//
//

// NOT COMPLETE

using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using SkiaSharp;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

// NOTE: Possible optimization:
// Several properties calculate dimensions on the fly; instead; they can 
// be stored in a field and only be recalculated when a style is changed (DefaultClientRect, for example)

namespace System.Windows.Forms
{
    public class Hwnd : IDisposable {
		#region Local Variables
		public static Hashtable	windows	= new Hashtable(100, 0.5f);
		//private const int	menu_height = 14;			// FIXME - Read this value from somewhere
		private static Dictionary<IntPtr, int> destroyed_windows = new Dictionary<IntPtr, int> (); 		// destroyed Hwnds for which we haven't gotten DestroyNotify yet
		
		private IntPtr		handle;
		public IntPtr		client_window;
        public IntPtr		whole_window;
		internal IntPtr		cursor;
		public Menu		menu;
		public TitleStyle	title_style;
		public FormBorderStyle	border_style;
		public bool		border_static;
        public int		x;
        public int		y;
        public int		width;
        public int		height;
		internal bool		allow_drop;
        public Hwnd		parent;
        public bool		visible;
		public bool		mapped;
		internal uint		opacity;
        public bool		enabled;
		public bool		zero_sized;
		internal ArrayList	invalid_list;
		public Rectangle	nc_invalid;
		public bool		expose_pending;
		public bool		nc_expose_pending;
		public bool		expose_missed;		// it was to be painted while it was hidden
		internal bool		configure_pending;
		public bool		resizing_or_moving; // Used by the X11 backend to track form resize/move
		internal bool		reparented;

		internal object		user_data;
		internal Rectangle	client_rectangle;
		public int		caption_height;
		public int		tool_caption_height;
		internal bool		whacky_wm;
		public bool		fixed_size;
		public bool		zombie; /* X11 only flag.  true if the X windows have been destroyed but we haven't been Disposed */
		public bool		topmost; /* X11 only. */
		public int		shown; // counts up with each window that is shown or brought to the front
		public (IntPtr after, bool top, bool bottom) zorder;
		internal Region		user_clip;
        public XEventQueue	queue;
        public WindowExStyles	initial_ex_style;
        public WindowStyles	initial_style;
		public FormWindowState cached_window_state = (FormWindowState)(-1);  /* X11 only field */
		internal Point		previous_child_startup_location = new Point (int.MinValue, int.MinValue);
		static internal Point	previous_main_startup_location = new Point (int.MinValue, int.MinValue);
		internal ArrayList children;

		[ThreadStatic]
		private static Bitmap bmp;
		[ThreadStatic]
		private static Graphics bmp_g;
		#endregion    // Local Variables

        private const SKColorType colorType = SKColorType.Rgba8888;
        private const GRSurfaceOrigin surfaceOrigin = GRSurfaceOrigin.BottomLeft;
        private GRContext grContext;
        private GRGlFramebufferInfo glInfo;
        private GRBackendRenderTarget renderTarget;
        private SKSurface surface;
        private SKCanvas canvas;
        private SKSizeI lastSize;

        // the client area as last painted, drawn by the compositor (FormsRender)
        public SKImage hwndbmp
        {
            get
            {
                return _hwndbmp;
            }
            set
            {
                _hwndbmp = value;
            }
        }

        public SKImage hwndbmpNC
        {
            get
            {
                return _hwndbmpNc;
            }
            set
            {
                _hwndbmpNc = value;
            }
        }

        // locks for some operations (used in XplatUIX11.cs)
        internal object configure_lock = new object ();
		// guards the invalid areas, their marks and the window's place in the paint queue. It is
		// taken before the queue's own lock, and never held while anything paints.
		public object expose_lock = new object ();
        private SKImage _hwndbmp;
        private SKImage _hwndbmpNc;

        // Retained client-area surface. Each WM_PAINT draws only its invalid area into it and then
        // publishes a snapshot as hwndbmp, so unchanged pixels are kept instead of re-recording or
        // replaying earlier paints.
        internal SKSurface paintSurface;
        internal int paintSaveCount;

        // A host that has a graphics chip sets this once, before the first window. Each paint is then
        // recorded, and PlayRecorded draws it on the chip. Without it a paint draws on the CPU.
        public static GRContext Gpu;

        // The recorded paints of all windows, in order. One without a picture says that its window is gone.
        private static readonly ConcurrentQueue<(Hwnd window, SKPicture picture)> recorded =
            new ConcurrentQueue<(Hwnd, SKPicture)>();

        internal static int Waiting => recorded.Count;

        // The client area as last played. Only the thread of PlayRecorded touches it, as the chip wants.
        private SKSurface chipSurface;
        private SKRect chipArea;

        internal void EndRecord(SKPictureRecorder recorder)
        {
            using (recorder)
                recorded.Enqueue((this, recorder.EndRecording()));
        }

        /// <summary>
        /// Draws what was painted since the last call onto the chip's surfaces. For the thread that owns
        /// Gpu alone, before it draws a frame. It takes the paints of hidden windows too, or they would
        /// pile up. XplatUIMine.PaintPending is set after a paint is recorded, so a host that waits for it
        /// clears it before this call.
        /// </summary>
        public static void PlayRecorded()
        {
            for (var left = recorded.Count; left > 0 && recorded.TryDequeue(out var next); left--)
                using (next.picture)
                    if (next.window.zombie)
                    {
                        next.window.chipSurface?.Dispose();
                        next.window.chipSurface = null;
                    }
                    else
                        next.window.Play(next.picture);
        }

        private void Play(SKPicture picture)
        {
            if (chipSurface == null || chipArea != picture.CullRect)
            {
                chipArea = picture.CullRect;
                var info = new SKImageInfo((int)chipArea.Width, (int)chipArea.Height, SKColorType.Rgba8888,
                    SKAlphaType.Premul);
                // a page that scrolls can be higher than the chip's largest picture, and stays on the CPU
                var surface = SKSurface.Create(Gpu, true, info) ?? SKSurface.Create(info);
                surface.Canvas.Clear(SKColors.Transparent);
                // what is on the screen stays until it is painted in the new size
                if (chipSurface != null)
                    surface.Canvas.DrawSurface(chipSurface, 0, 0);
                chipSurface?.Dispose();
                chipSurface = surface;
            }

            chipSurface.Canvas.DrawPicture(picture);
            DrawNeeded = true;
        }

        /// <summary>Whether the client area has been painted. For the thread that draws the frames.</summary>
        public bool HasClient => chipSurface != null || _hwndbmp != null;

        /// <summary>
        /// The size of the client area as last painted on the chip. It is behind the window's when that has just
        /// grown. For the thread that draws the frames.
        /// </summary>
        public SKSizeI Painted => chipSurface == null ? SKSizeI.Empty : new SKSizeI((int)chipArea.Width, (int)chipArea.Height);

        /// <summary>Draws the client area as last painted. For the thread that draws the frames.</summary>
        public void DrawClient(SKCanvas canvas, float x, float y)
        {
            if (chipSurface != null)
                canvas.DrawSurface(chipSurface, x, y);
            else if (_hwndbmp != null)
                canvas.DrawImage(_hwndbmp, x, y);
        }

        internal SKSurface GetPaintSurface(int width, int height)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            var surface = paintSurface;
            if (surface != null && paintSurfaceWidth == width && paintSurfaceHeight == height)
                return surface;

            surface = SKSurface.Create(new SKImageInfo(width, height, SKImageInfo.PlatformColorType,
                SKAlphaType.Premul));
            // keep what is already on screen; after a resize hwndbmp is cleared and everything repaints
            var current = _hwndbmp;
            if (current != null)
                surface.Canvas.DrawImage(current, 0, 0);
            paintSurface?.Dispose();
            paintSurface = surface;
            paintSurfaceWidth = width;
            paintSurfaceHeight = height;
            return surface;
        }

        private int paintSurfaceWidth;
        private int paintSurfaceHeight;
        public bool inonpaint;
        public string Text;

        #region Constructors and destructors
        public Hwnd() {
			x = 0;
			y = 0;
			width = 0;
			height = 0;
			visible = false;
			menu = null;
			border_style = FormBorderStyle.None;
			client_window = IntPtr.Zero;
			whole_window = IntPtr.Zero;
			cursor = IntPtr.Zero;
			handle = IntPtr.Zero;
			parent = null;
			invalid_list = new ArrayList();
			expose_pending = false;
			nc_expose_pending = false;
			enabled = true;
			reparented = false;
			client_rectangle = Rectangle.Empty;
			opacity = 0xffffffff;
			fixed_size = false;
			children = new ArrayList ();
			resizing_or_moving = false;
			whacky_wm = false;
			topmost = false;
		}

		~Hwnd()
        {
            try
            {
                Dispose();
            }
            catch
            {

            }
        }

		public void Dispose() {
			expose_pending = false;
			nc_expose_pending = false;
			Parent = null;
			lock (windows) {
				windows.Remove(client_window);
				windows.Remove(whole_window);
			}
            client_window = IntPtr.Zero;
			whole_window = IntPtr.Zero;
			zombie = true;
            // the compositor draws these under paintlock
            lock (XplatUIMine.paintlock)
            {
                _hwndbmp?.Dispose();
                _hwndbmp = null;
                _hwndbmpNc?.Dispose();
                _hwndbmpNc = null;
            }
            paintSurface?.Dispose();
            paintSurface = null;
            if (Gpu != null)
                recorded.Enqueue((this, null));
            GC.SuppressFinalize(this);
        }
		#endregion

		#region	Static Methods
		public static Hwnd ObjectFromWindow(IntPtr window) {
			Hwnd rv;
			lock (windows) {
				rv = (Hwnd)windows[window];
			}
			return rv;
		}

		public static Hwnd ObjectFromHandle(IntPtr handle) {
			//return (Hwnd)(((GCHandle)handle).Target);
			Hwnd rv;
			lock (windows) {
				rv = (Hwnd)windows[handle];
			}
			return rv;
		}

		public static IntPtr HandleFromObject(Hwnd obj) {
			return obj.handle;
		}

		public static Hwnd GetObjectFromWindow(IntPtr window) {
			Hwnd rv;
			lock (windows) {
				rv = (Hwnd)windows[window];
			}
			return rv;
		}

		public static IntPtr GetHandleFromWindow(IntPtr window) {
			Hwnd	hwnd;

			lock (windows) {
				hwnd = (Hwnd)windows[window];
			}
			if (hwnd != null) {
				return hwnd.handle;
			} else {
				return IntPtr.Zero;
			}
		}

		public static Borders GetBorderWidth (CreateParams cp)
		{
			Borders border_size = new Borders ();

			Size windowborder = ThemeEngine.Current.BorderSize; /*new Size (1, 1);*/ // This is the only one that can be changed from the display properties in windows.
			Size border = ThemeEngine.Current.BorderStaticSize; /*new Size (1, 1);*/
			Size clientedge = ThemeEngine.Current.Border3DSize; /*new Size (2, 2);*/
			Size thickframe = new Size (2 + windowborder.Width, 2 + windowborder.Height);
			Size dialogframe = ThemeEngine.Current.BorderSizableSize; /* new Size (3, 3);*/
			
			if (cp.IsSet (WindowStyles.WS_CAPTION)) {
				border_size.Inflate (dialogframe);
			} else if (cp.IsSet (WindowStyles.WS_BORDER)) {
				if (cp.IsSet (WindowExStyles.WS_EX_DLGMODALFRAME)) {
					if (cp.IsSet (WindowStyles.WS_THICKFRAME) && (cp.IsSet (WindowExStyles.WS_EX_STATICEDGE) || cp.IsSet (WindowExStyles.WS_EX_CLIENTEDGE))) {
						border_size.Inflate (border);
					}
				} else {
					border_size.Inflate (border);
				}
			} else if (cp.IsSet (WindowStyles.WS_DLGFRAME)) {
				border_size.Inflate (dialogframe);
			}

			if (cp.IsSet (WindowStyles.WS_THICKFRAME)) {
				if (cp.IsSet (WindowStyles.WS_DLGFRAME)) {
					border_size.Inflate (border);
				} else {
					border_size.Inflate (thickframe);
				}
			}

			bool only_small_border;
			Size small_border = Size.Empty;

			only_small_border = cp.IsSet (WindowStyles.WS_THICKFRAME) || cp.IsSet (WindowStyles.WS_DLGFRAME);
			if (only_small_border && cp.IsSet (WindowStyles.WS_THICKFRAME) && !cp.IsSet (WindowStyles.WS_BORDER) && !cp.IsSet (WindowStyles.WS_DLGFRAME)) {
				small_border = border;
			}

			if (cp.IsSet (WindowExStyles.WS_EX_CLIENTEDGE | WindowExStyles.WS_EX_DLGMODALFRAME)) {
				border_size.Inflate (clientedge + (only_small_border ? small_border : dialogframe));
			} else if (cp.IsSet (WindowExStyles.WS_EX_STATICEDGE | WindowExStyles.WS_EX_DLGMODALFRAME)) {
				border_size.Inflate (only_small_border ? small_border : dialogframe);
			} else if (cp.IsSet (WindowExStyles.WS_EX_STATICEDGE | WindowExStyles.WS_EX_CLIENTEDGE)) {
				border_size.Inflate (border + (only_small_border ? Size.Empty : clientedge));
			} else {
				if (cp.IsSet (WindowExStyles.WS_EX_CLIENTEDGE)) {
					border_size.Inflate (clientedge);
				}
				if (cp.IsSet (WindowExStyles.WS_EX_DLGMODALFRAME) && !cp.IsSet (WindowStyles.WS_DLGFRAME)) {
					border_size.Inflate (cp.IsSet (WindowStyles.WS_THICKFRAME) ? border : dialogframe);
				}
				if (cp.IsSet (WindowExStyles.WS_EX_STATICEDGE)) {
					if (cp.IsSet (WindowStyles.WS_THICKFRAME) || cp.IsSet (WindowStyles.WS_DLGFRAME)) {
						border_size.Inflate (new Size (-border.Width, -border.Height));
					} else {
						border_size.Inflate (border);
					}
				}
			}
			
			return border_size;
		}

		public static Rectangle	GetWindowRectangle (CreateParams cp, Menu menu)
		{
			return GetWindowRectangle (cp, menu, Rectangle.Empty);
		}

		public static Rectangle GetWindowRectangle (CreateParams cp, Menu menu, Rectangle client_rect)
		{
			Rectangle rect;
			Borders borders;

			borders = GetBorders (cp, menu);

			rect = new Rectangle (Point.Empty, client_rect.Size);
			rect.Y -= borders.top;
			rect.Height += borders.top + borders.bottom;
			rect.X -= borders.left;
			rect.Width += borders.left + borders.right;

#if debug
			Console.WriteLine ("GetWindowRectangle ({0}, {1}, {2}): {3}", cp, menu != null, client_rect, rect);
#endif
			return rect;
		}
		
		public Rectangle GetClientRectangle (int width, int height)
		{
			CreateParams cp = new CreateParams ();
			cp.WindowStyle = initial_style;
			cp.WindowExStyle = initial_ex_style;
			return GetClientRectangle (cp, menu, width, height);
		}

		// This could be greatly optimized by caching the outputs and only updating when something is moved
		// in the parent planar space.  To do that we need to track z-order in the parent space as well
		public ArrayList GetClippingRectangles ()
		{
			ArrayList masks = new ArrayList ();

			if (x < 0) {
				masks.Add (new Rectangle (0, 0, x*-1, Height));
				if (y < 0) {
					masks.Add (new Rectangle (x*-1, 0, Width, y*-1));
				}
			} else if (y < 0) {
				masks.Add (new Rectangle (0, 0, Width, y*-1));
			}

			foreach (Hwnd child in children) {
				if (child.visible)
					masks.Add (new Rectangle (child.X, child.Y, child.Width, child.Height));
			}

			if (parent == null) {
				return masks;
			}

			ArrayList siblings = parent.children;

			foreach (Hwnd sibling in siblings) {
				IntPtr sibling_handle = whole_window;

				if (sibling == this)
					continue;
				
				// This entire method should be cached to find all higher views at the time of query
				do {
					sibling_handle = XplatUI.GetPreviousWindow (sibling_handle);

					if (sibling_handle == sibling.WholeWindow && sibling.visible) {

						Rectangle intersect = Rectangle.Intersect (new Rectangle (X, Y, Width, Height), new Rectangle (sibling.X, sibling.Y, sibling.Width, sibling.Height));
				
						if (intersect == Rectangle.Empty)
							continue;
					
						intersect.X -= X;
						intersect.Y -= Y;

						masks.Add (intersect);
					}
				} while (sibling_handle != IntPtr.Zero);
			}

			return masks;
		}

		public static Borders GetBorders (CreateParams cp, Menu menu)
		{

			Borders borders = new Borders ();

			if (menu != null) {
				int menu_height = menu.Rect.Height;
				if (menu_height == 0)
					menu_height = ThemeEngine.Current.CalcMenuBarSize (GraphicsContext, menu, cp.Width);
				borders.top += menu_height;
			}
			
			if (cp.IsSet (WindowStyles.WS_CAPTION)) {
				int caption_height;
				if (cp.IsSet (WindowExStyles.WS_EX_TOOLWINDOW)) {
					caption_height = ThemeEngine.Current.ToolWindowCaptionHeight;
				} else {
					caption_height = ThemeEngine.Current.CaptionHeight;
				}
				borders.top += caption_height;
			}

			Borders border_width = GetBorderWidth (cp);

			borders.left += border_width.left;
			borders.right += border_width.right;
			borders.top += border_width.top;
			borders.bottom += border_width.bottom;
			
			return borders;
		}

		public static Rectangle GetClientRectangle(CreateParams cp, Menu menu, int width, int height) {
			Rectangle rect;
			Borders borders;

			borders = GetBorders (cp, menu); 
			
			rect = new Rectangle(0, 0, width, height);
			rect.Y += borders.top;
			rect.Height -= borders.top + borders.bottom;
			rect.X += borders.left;
			rect.Width -= borders.left + borders.right;
			
#if debug
			Console.WriteLine ("GetClientRectangle ({0}, {1}, {2}, {3}): {4}", cp, menu != null, width, height, rect);
#endif
			
			return rect;
		}
		
		public static Graphics GraphicsContext {
			get {
				if (bmp_g == null) {
					//bmp = new Bitmap (1, 1, SKColorType.Bgra8888);
                    bmp = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
                    bmp_g = Graphics.FromImage((Image) bmp);
                }
			
				return bmp_g;
			}
		}

		private static void AddDestroyedWindow(IntPtr window)
		{
			int refcount;
			if (window != IntPtr.Zero)
			{
				destroyed_windows.TryGetValue(window, out refcount);
				destroyed_windows[window] = refcount + 1;
			}
		}

		public static bool IsBeingDestroyed(IntPtr window)
		{
			lock (destroyed_windows) {
				return destroyed_windows.ContainsKey(window);
			}
		}

		public static void FinishAsyncDestroy(IntPtr window)
		{
			lock (destroyed_windows) {
				if (destroyed_windows.TryGetValue(window, out int refcount)) {
					if (refcount <= 1)
						destroyed_windows.Remove(window);
					else
						destroyed_windows[window] = refcount - 1;
				}
			}
		}
		#endregion	// Static Methods

		#region Instance Properties
		public FormBorderStyle BorderStyle {
			get {
				return border_style;
			}

			set {
				border_style = value;
			}
		}

		public Rectangle ClientRect {
			get {
				if (client_rectangle == Rectangle.Empty) {
					return DefaultClientRect;
				}
				return client_rectangle;
			}

			set {
				client_rectangle = value;
			}
		}

		public IntPtr Cursor {
			get {
				return cursor;
			}

			set {
				cursor = value;
			}
		}

		public IntPtr ClientWindow {
			get {
				return client_window;
			}

			set {
				client_window = value;
				handle = value;

				zombie = false;

				if (client_window != IntPtr.Zero) {
					lock (windows) {
						if (windows[client_window] == null) {
							windows[client_window] = this;
						}
					}
				}
			}
		}

		public Region UserClip {
			get {
				return user_clip;
			}

			set {
				user_clip = value;
			}
		}

		public Rectangle DefaultClientRect {
			get {
				// We pass a Zero for the menu handle so the menu size is
				// not computed this is done via an WM_NCCALC
				CreateParams cp = new CreateParams ();
				Rectangle rect;
				
				cp.WindowStyle = initial_style;
				cp.WindowExStyle = initial_ex_style;

				rect = GetClientRectangle (cp, null, width, height);

				return rect;
			}
		}

		public bool ExposePending {
			get {
				return expose_pending;
			}
		}

		public IntPtr Handle {
			get {
				if (handle == IntPtr.Zero) {
					throw new ArgumentNullException("Handle", "Handle is not yet assigned, need a ClientWindow");
				}
				return handle;
			}
		}

		public int Height {
			get {
				return height;
			}

			set {
				height = value;
			}
		}

		public Menu Menu {
			get {
				return menu;
			}

			set {
				menu = value;
			}
		}

		public bool Reparented {
			get {
				return reparented;
			}

			set {
				reparented = value;
			}
		}

		public uint Opacity {
			get {
				return opacity;
			}

			set {
				opacity = value;
			}
		}

		public XEventQueue Queue {
			get {
				return queue;
			}

			set {
				queue = value;
			}
		}
        
		public bool Enabled {
			get {
				if (!enabled) {
					return false;
				}

				var above = parent; // read once, see GetParent2
				if (above != null) {
					return above.Enabled;
				}

				return true;
			}

			set {
				enabled = value;
			}
		}

		public IntPtr EnabledHwnd {
			get {
				if (Enabled || parent == null) {
					return Handle;
				}

				return parent.EnabledHwnd;
			}
		}

		public Point MenuOrigin {
			get {
				Form frm = Control.FromHandle (handle) as Form;
				if (frm != null && frm.window_manager != null)		
					return frm.window_manager.GetMenuOrigin ();

				Point	pt;
				Size	border_3D_size = ThemeEngine.Current.Border3DSize;

				pt = new Point(0, 0);

				if (border_style == FormBorderStyle.Fixed3D) {
					pt.X += border_3D_size.Width;
					pt.Y += border_3D_size.Height;
				} else if (border_style == FormBorderStyle.FixedSingle) {
					pt.X += 1;
					pt.Y += 1;
				}

				if (this.title_style == TitleStyle.Normal)  {
					pt.Y += caption_height;
				} else if (this.title_style == TitleStyle.Tool)  {
					pt.Y += tool_caption_height;
				}

				return pt;
			}
		}

		public Rectangle Invalid {
			get {
				if (invalid_list.Count == 0)
					return Rectangle.Empty;

				Rectangle result = (Rectangle)invalid_list[0];
				for (int i = 1; i < invalid_list.Count; i ++) {
					result = Rectangle.Union (result, (Rectangle)invalid_list[i]);
				}
				return result;
			}
		}

		public Rectangle[] ClipRectangles {
			get {
				return (Rectangle[]) invalid_list.ToArray (typeof (Rectangle));
 			}
 		}

		public Rectangle NCInvalid {
			get { return nc_invalid; }
			set { nc_invalid = value; }

		}

		public bool NCExposePending {
			get {
				return nc_expose_pending;
			}
		}

		public Hwnd Parent {
			get {
				return parent;
			}

			set {
				if (parent != null)
					parent.children.Remove (this);
				parent = value;
				if (parent != null)
					parent.children.Add (this);
			}
		}

		public bool Mapped {
			get {
				if (!mapped) {
					return false;
				}

				var above = parent; // read once, see GetParent2
				if (above != null) {
					return above.Mapped;
				}

				return true;
			}

			set {
				mapped = value;
			}
		}

		public int CaptionHeight {
			get { return caption_height; }
			set { caption_height = value; }
		}

		public int ToolCaptionHeight {
			get { return tool_caption_height; }
			set { tool_caption_height = value; }
		}

		public TitleStyle TitleStyle {
			get {
				return title_style;
			}

			set {
				title_style = value;
			}
		}

		public object UserData {
			get {
				return user_data;
			}

			set {
				user_data = value;
			}
		}

		public IntPtr WholeWindow {
			get {
				return whole_window;
			}

			set {
				whole_window = value;

				zombie = false;

				if (whole_window != IntPtr.Zero) {
					lock (windows) {
						if (windows[whole_window] == null) {
							windows[whole_window] = this;
						}
					}
				}
			}
		}

		public int Width {
			get {
				return width;
			}

			set {
				width = value;
			}
		}

		public bool Visible {
			get {
				return visible;
			}

			set {
				visible = value;
			}
		}

		public int X {
			get {
				return x;
			}

			set {
				x = value;
			}
		}

		public int Y {
			get {
				return y;
			}

			set {
				y = value;
			}
		}

		/// <summary>
		/// set when it need to be rendered to screen
		/// </summary>
        public bool DrawNeeded { get; set; }

        #endregion	// Instance properties

		#region Methods
		public void AddInvalidArea(int x, int y, int width, int height) {
			AddInvalidArea(new Rectangle(x, y, width, height));
		}

		public void AddInvalidArea(Rectangle rect) {
			ArrayList tmp = new ArrayList ();
			foreach (Rectangle r in invalid_list.ToArray()) {
				if (!rect.Contains (r)) {
					tmp.Add (r);
				}
			}
			tmp.Add (rect);
			invalid_list = tmp;
		}

		public void ClearInvalidArea() {
			invalid_list.Clear();
			expose_pending = false;
		}

		public void AddNcInvalidArea(int x, int y, int width, int height) {
			if (nc_invalid == Rectangle.Empty) {
				nc_invalid = new Rectangle (x, y, width, height);
				return;
			}

			int right, bottom;
			right = Math.Max (nc_invalid.Right, x + width);
			bottom = Math.Max (nc_invalid.Bottom, y + height);
			nc_invalid.X = Math.Min (nc_invalid.X, x);
			nc_invalid.Y = Math.Min (nc_invalid.Y, y);

			nc_invalid.Width = right - nc_invalid.X;
			nc_invalid.Height = bottom - nc_invalid.Y;
		}

		public void AddNcInvalidArea(Rectangle rect) {
			if (nc_invalid == Rectangle.Empty) {
				nc_invalid = rect;
				return;
			}
			nc_invalid = Rectangle.Union (nc_invalid, rect);
		}

		public void ClearNcInvalidArea() {
			nc_invalid = Rectangle.Empty;
			nc_expose_pending = false;
		}

		public override string ToString() {
			return String.Format("Hwnd, Mapped:{3} ClientWindow:0x{0:X}, WholeWindow:0x{1:X}, Zombie={4}, Parent:[{2:X}]", client_window.ToInt32(), whole_window.ToInt32(), parent != null ? parent.ToString() : "<null>", Mapped, zombie);
		}

		public static Point GetNextStackedFormLocation (CreateParams cp)
		{
			if (cp.control == null)
				return Point.Empty;
		
			MdiClient parent = cp.control.Parent as MdiClient;
			if (parent != null)
				return parent.GetNextStackedFormLocation (cp);

			int X = cp.X;
			int Y = cp.Y;
			Point previous, next;
			Rectangle within;

			previous = Hwnd.previous_main_startup_location;
			within = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;

			if (previous.X == int.MinValue || previous.Y == int.MinValue) {
				next = Point.Empty;
			} else {
				next = new Point (previous.X + 22, previous.Y + 22);
			}

			if (!within.Contains (next.X * 3, next.Y * 3)) {
				next = Point.Empty;
			}

			if (next == Point.Empty && cp.Parent == IntPtr.Zero) {
				next = new Point (22, 22);
			}

			Hwnd.previous_main_startup_location = next;

			return next;
		}

		public void BeginAsyncDestroy()
		{
			// In X11, an XDestroyWindow call may not take effect immediately. In case
			// the window id is reassigned, we have to ignore any events up to and
			// including the DestroyNotify, but we also have to remove them from the
			// hwnd table so we can track the current Hwnd in case of reuse.
			//
			// Therefore, window destruction is a multi-step process: StartAsyncDestroy
			// when we call XDestroyWindow and FinishAsyncDestroy(hwnd) when we get a
			// DestroyNotify.
			lock (destroyed_windows) {
				AddDestroyedWindow(client_window);
				AddDestroyedWindow(whole_window);
			}
			Dispose();
		}

		#endregion	// Methods
		
		public struct Borders
		{
			public int top;
			public int bottom;
			public int left;
			public int right;

			public void Inflate (Size size)
			{
				left += size.Width;
				right += size.Width;
				top += size.Height;
				bottom += size.Height;
			}

			public override string ToString ()
			{
				return string.Format("{{top={0}, bottom={1}, left={2}, right={3}}}", top, bottom, left, right);
			}
			
			public static bool operator == (Borders a, Borders b)
			{
				return (a.left == b.left && a.right == b.right && a.top == b.top && a.bottom == b.bottom);
			}
			
			public static bool operator != (Borders a, Borders b)
			{
				return !(a == b);
			}

			public override bool Equals (object obj)
			{
				return base.Equals (obj);
			}

			public override int GetHashCode ()
			{
				return base.GetHashCode ();
			}
		}
	}
}
