using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace AirToss.UI;

public sealed partial class MainWindow
{
    void NavPaneLoaded(object sender, RoutedEventArgs args) => QueueNavIndicator(false);
    void NavPaneSizeChanged(object sender, SizeChangedEventArgs args) => QueueNavIndicator(false);

    void QueueNavIndicator(bool animate)
    {
        DispatcherQueue.TryEnqueue(() => UpdateNavIndicator(animate));
    }

    void UpdateNavIndicator(bool animate)
    {
        if (closed || !NavIndicatorLayer.IsLoaded) return;
        var item = currentPage switch
        {
            AppPage.Mixer => NavItemMixer,
            AppPage.Logs => NavItemLogs,
            AppPage.LiveDelay => NavItemLiveDelay,
            AppPage.Hub => NavItemHub,
            AppPage.Settings => NavItemSettings,
            _ => NavItemPlay
        };
        if (!item.IsLoaded || item.ActualHeight <= 0) return;
        Point location = item.TransformToVisual(NavIndicatorLayer).TransformPoint(new Point(0, 0));
        double x = location.X + 2;
        const double restingHeight = 24;
        double y = location.Y + (item.ActualHeight - restingHeight) / 2;
        double fromX = NavIndicatorOffset.X;
        double fromY = NavIndicatorOffset.Y;
        double fromHeight = restingHeight * NavIndicatorScale.ScaleY;
        bool wasVisible = NavIndicator.Opacity > 0;
        navIndicatorTransition?.Stop();
        NavIndicatorOffset.X = x;
        NavIndicatorOffset.Y = y;
        NavIndicator.Height = restingHeight;
        NavIndicatorScale.ScaleY = 1;
        NavIndicator.Opacity = 1;
        if (!animate || !wasVisible || !uiSettings.AnimationsEnabled) return;
        var duration = TimeSpan.FromMilliseconds(340);
        var moveX = new DoubleAnimation { From = fromX, To = x, Duration = new Duration(duration), EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        // The leading edge reaches toward the destination first; the trailing edge follows.
        // Both edges meet again at the resting height, including after a rapid retarget.
        double middleTop = Math.Min(fromY, y);
        double middleBottom = Math.Max(fromY + fromHeight, y + restingHeight);
        var moveY = new DoubleAnimationUsingKeyFrames();
        var stretch = new DoubleAnimationUsingKeyFrames();
        var easing = new SineEase { EasingMode = EasingMode.EaseInOut };
        moveY.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = fromY });
        moveY.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(170)), Value = middleTop, EasingFunction = easing });
        moveY.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(duration), Value = y, EasingFunction = easing });
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = fromHeight / restingHeight });
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(170)), Value = (middleBottom - middleTop) / restingHeight, EasingFunction = easing });
        stretch.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(duration), Value = 1, EasingFunction = easing });
        Storyboard.SetTarget(moveX, NavIndicatorOffset);
        Storyboard.SetTargetProperty(moveX, "X");
        Storyboard.SetTarget(moveY, NavIndicatorOffset);
        Storyboard.SetTargetProperty(moveY, "Y");
        Storyboard.SetTarget(stretch, NavIndicatorScale);
        Storyboard.SetTargetProperty(stretch, "ScaleY");
        navIndicatorTransition = new Storyboard { FillBehavior = FillBehavior.Stop };
        navIndicatorTransition.Children.Add(moveX);
        navIndicatorTransition.Children.Add(moveY);
        navIndicatorTransition.Children.Add(stretch);
        navIndicatorTransition.Begin();
    }
}
