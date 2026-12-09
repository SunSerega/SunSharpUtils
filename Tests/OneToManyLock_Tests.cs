using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SunSharpUtils.Threading.Tests;

[TestClass]
public class OneToManyLock_Tests
{

    //TODO Put into a separate, non-testing project, so that all tests can be run without a GUI
    // - Actually, this doesn't doesn't run forever, but might still fail on no-GUI environments
    [TestMethod]
    public void VisualStressTest()
    {
        var errors = new ConcurrentBag<Exception>();
        var err_handler = new Err.InitedHandler(errors.Add);

        var l = new OneToManyLock();

        var one_priority = true;

        var one_thr_c = 3;
        var many_thr_c = 100;

        var one_rep_c = 10;
        var many_rep_c = 1000;

        var l_counters = new Lock();
        var one_counter = 0;
        var many_counter = 0;

        var threads = new List<Thread>();

        var done_one = 0;
        var done_many = 0;

        for (var i = 0; i<one_thr_c; ++i)
        {
            void one_thr()
            {
                Thread.Sleep(1000);
                for (Int32 i = 0; i<one_rep_c; ++i)
                {
                    l.OneLocked(() =>
                    {
                        lock (l_counters)
                            one_counter++;
                        Thread.Sleep(100);
                        lock (l_counters)
                            one_counter--;
                    }, one_priority);
                    Interlocked.Increment(ref done_one);
                    Thread.Sleep(1000);
                }
            }
            threads.Add(new Thread(() => Err.HandleDuring(one_thr))
            {
                Name = $"One thr [{i}]"
            });
        }

        for (var i = 0; i<many_thr_c; ++i)
        {
            void many_thr()
            {
                Thread.Sleep(1000);
                for (Int32 i = 0; i<many_rep_c; ++i)
                {
                    l.ManyLocked(() =>
                    {
                        lock (l_counters)
                            many_counter++;
                        Thread.Sleep(10);
                        lock (l_counters)
                            many_counter--;
                    });
                    Interlocked.Increment(ref done_many);
                    //Thread.Sleep(1000);
                }
            }
            threads.Add(new Thread(() => Err.HandleDuring(many_thr))
            {
                Name = $"Many thr [{i}]"
            });
        }

        foreach (var thr in threads)
            thr.Start();

        var win_thr = new Thread(() => Err.HandleDuring(() =>
        {
            static UIElement make_otp_line(String name, out TextBlock tb) => new Viewbox
            {
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock{ Text = $"{name}: " },
                        (tb = new TextBlock()),
                    }
                }
            };

            var g = new Grid
            {
                Children =
                {
                    make_otp_line("tested (one)", out var tb_tested_one),
                    make_otp_line("tested (many)", out var tb_tested_many),
                    make_otp_line("one", out var tb_one),
                    make_otp_line("many", out var tb_many),
                }
            };
            foreach (UIElement child in g.Children)
            {
                Grid.SetRow(child, g.RowDefinitions.Count);
                g.RowDefinitions.Add(new()
                {
                    Height=new(1, GridUnitType.Star)
                });
            }
            var w = new Window()
            {
                Content = g,
                WindowState = WindowState.Maximized,
            };

            new DispatcherTimer(TimeSpan.FromSeconds(1/60d), DispatcherPriority.Normal, (o, e) =>
            {
                tb_tested_one.Text = $"{done_one} / {one_thr_c*one_rep_c}";
                tb_tested_many.Text = $"{done_many} / {many_thr_c*many_rep_c}";
                tb_one.Text = one_counter.ToString();
                tb_many.Text = many_counter.ToString();
            }, w.Dispatcher).Start();

            w.Show();
            Dispatcher.Run();
        }));
        win_thr.SetApartmentState(ApartmentState.STA);
        win_thr.Start();

        while (true)
        {
            threads.RemoveAll(thr => !thr.IsAlive);
            if (threads.Count == 0)
                break;

            using var lock_scope = l_counters.EnterScope();
            if (one_counter!=0 && many_counter!=0)
                throw new InvalidOperationException($"one_counter={one_counter} many_counter={many_counter}");
            if (one_counter>1)
                throw new InvalidOperationException($"one_counter={one_counter}");
            if (many_counter>many_thr_c)
                throw new InvalidOperationException($"one_counter={one_counter} many_thr_c={many_thr_c}");

        }

        Dispatcher.FromThread(win_thr).InvokeShutdown();
        win_thr.Join();

        if (!errors.IsEmpty)
            throw new AggregateException(errors);
    }

}