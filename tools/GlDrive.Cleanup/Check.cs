#if DEBUG
using System.IO;
using System.Text.Json;
using GlDrive.Services.Automation;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Threading;

namespace GlDrive.Cleanup;

internal static class Check
{
    // Only disposable fixtures may be removed by the test.
    public static int Run(string dir)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var root=Directory.CreateTempSubdirectory("GlDriveReview-");
        try
        {
            void FileAt(string name,string bytes)
            {
                var path=Path.Combine(root.FullName,name);
                File.WriteAllText(path,bytes);
                File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddDays(-120));
            }
            FileAt("Lake Road.2023.1080p.mkv","first");
            FileAt("Lake Road.2023.2160p.mkv","second");
            FileAt("North Shore.2025.1080p.mkv","abc");
            FileAt("North Shore.backup.mp4","abc");
            FileAt("Summit.sample.mkv","clip");
            FileAt("First Light.S01E01.mkv","Episode");
            FileAt("Thumbs.db","cache");
            var review=new Review(root.FullName);
            void Scan()
            {
                var scan=review.Scan();
                var frame=new DispatcherFrame();
                scan.ContinueWith(_=>review.Dispatcher.BeginInvoke(()=>frame.Continue=false));
                Dispatcher.PushFrame(frame);
                scan.GetAwaiter().GetResult();
            }
            Scan();
            if(review.Table.Items.Count!=5 || review.ReviewButton.IsEnabled) throw new Exception("Initial selection or count");
            review.SelectCopies.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!review.ReviewButton.IsEnabled || !review.Summary.Text.Contains("1 selected")) throw new Exception("Copy selection");
            review.Search.Text="Lake Road";
            if(!review.ReviewButton.IsEnabled || review.Table.Items.Count!=2 || !review.Summary.Text.Contains("1 hidden")) throw new Exception("Filtered selection");
            review.AddShown.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!review.Summary.Text.Contains("2 skipped")) throw new Exception("Do not pick an edition automatically");
            review.Search.Text="Summit";
            review.AddShown.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(!review.Summary.Text.Contains("2 selected")) throw new Exception("Add filtered sample to duplicate");
            review.PickedOnly.IsChecked=true;
            review.PickedOnly.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(review.Table.Items.Count!=2) throw new Exception("Combined selection");
            review.Clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if(review.ReviewButton.IsEnabled) throw new Exception("Clear hidden picks");
            review.Search.Clear();
            var content=(Grid)review.Content;
            content.Background=review.Background;
            content.Measure(new Size(1140,780)); content.Arrange(new Rect(0,0,1140,780)); content.UpdateLayout();
            review.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
            content.UpdateLayout();
            var image = new RenderTargetBitmap(1140,780,96,96,PixelFormats.Pbgra32);
            var drawing = new DrawingVisual();
            using (var dc=drawing.RenderOpen()) {
                dc.DrawRectangle(review.Background,null,new Rect(0,0,1140,780));
                dc.DrawRectangle(new VisualBrush(content),null,new Rect(22,22,1096,736));
            }
            image.Render(drawing);
            var writer=new PngBitmapEncoder();
            writer.Frames.Add(BitmapFrame.Create(image));
            using(var stream=File.Create(Path.Combine(dir,"cleanup.png"))) writer.Save(stream);
            review.Category.SelectedIndex=1; Scan();
            if(review.Table.Items.Count!=2 || review.ReviewButton.IsEnabled || !review.BestVersions.IsEnabled) throw new Exception("Other editions scan");
            var fixtures=review.Table.Items.Cast<Review.Candidate>().Select(x=>x.File).ToArray();
            var best=new GlDrive.UI.EditionReviewWindow(review,fixtures,true);
            var panel=(DockPanel)best.Content;
            var actions=panel.Children.OfType<StackPanel>().SelectMany(x=>x.Children.OfType<WrapPanel>()).Single();
            if (!actions.Children.OfType<Button>().Any(x=>x.Content?.ToString()=="Delete permanently…") ||
                !actions.Children.OfType<Button>().Any(x=>x.Content?.ToString()=="Quarantine"))
                throw new Exception("Version review lacks confirmation");
            best.Close();
            var storage=new GlDrive.UI.StorageCareWindow(root.FullName);
            if(storage.Content is not ScrollViewer) throw new Exception("Missing storage tools");
            storage.Close();
            foreach(Review.Candidate row in review.Table.Items) row.Pick=true;
            review.Table.SelectedIndex=0;
            review.SummaryUpdate();
            if(!review.ReviewButton.IsEnabled || review.BestVersions.IsEnabled || !review.Summary.Text.StartsWith("Both")) throw new Exception("Missing conflict review");
            review.Category.SelectedIndex=2; Scan();
            if(review.Table.Items.Count!=1) throw new Exception("Duplicate scan");
            review.Category.SelectedIndex=8; Scan();
            if(review.Table.Items.Count!=1) throw new Exception("Cache scan");
            if(root.GetFiles().Length!=7) throw new Exception("Unexpected file count");
            review.Category.SelectedIndex=3; Scan();
            var sample=review.Table.Items.Cast<Review.Candidate>().Single().File;
            var path=Path.Combine(root.FullName,"Summit.sample.mkv");
            if(sample.ArchiveFiles.Single()!=path) throw new Exception("Expected only the test sample");
            var service=new ApplicationAutomation(()=>throw new NotSupportedException());
            var request=JsonSerializer.SerializeToElement(new {
                root=root.FullName, kind="samples", files=new[]{path}, revisions=new[]{sample.Revision}
            });
            Task.Run(async ()=>await service.ExecuteAsync("cleanup.delete",request,default)).GetAwaiter().GetResult();
            if(File.Exists(path) || root.GetFiles().Length!=6) throw new Exception("Sample removal failed");
            File.WriteAllText(Path.Combine(dir,"result.txt"),"Verified filters, clearing, categories, duplicate selection, shared version review, conflict protection and disposable sample removal");
            return 0;
        }
        catch(Exception ex) { File.WriteAllText(Path.Combine(dir,"result.txt"),ex.ToString()); return 1; }
        finally
        {
            foreach(var file in root.GetFiles()) file.Delete();
            root.Delete();
        }
    }
}
#endif
