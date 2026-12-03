using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

#if PIPELINE_FRAMES
class PipelineFrames
{
    public static void Frame01(PipelineData data) { Frame02(data); }
    public static void Frame02(PipelineData data) { Frame03(data); }
    public static void Frame03(PipelineData data) { Frame04(data); }
    public static void Frame04(PipelineData data) { Frame05(data); }
    public static void Frame05(PipelineData data) { Frame06(data); }
    public static void Frame06(PipelineData data) { Frame07(data); }
    public static void Frame07(PipelineData data) { Frame08(data); }
    public static void Frame08(PipelineData data) { Frame09(data); }
    public static void Frame09(PipelineData data) { Frame10(data); }
    public static void Frame10(PipelineData data) { Frame11(data); }
    public static void Frame11(PipelineData data) { Frame12(data); }
    public static void Frame12(PipelineData data) { Frame13(data); }
    public static void Frame13(PipelineData data) { Frame14(data); }
    public static void Frame14(PipelineData data) { Frame15(data); }
    public static void Frame15(PipelineData data) { Frame16(data); }
    public static void Frame16(PipelineData data) { Frame17(data); }
    public static void Frame17(PipelineData data) { Frame18(data); }
    public static void Frame18(PipelineData data) { Frame19(data); }
    public static void Frame19(PipelineData data) { Frame20(data); }
    public static void Frame20(PipelineData data) { MonoTarget.PipelineStop(data); }
}

sealed class PipelineData
{
    public int Int0 = 10, Int1 = 11, Int2 = 12, Int3 = 13, Int4 = 14, Int5 = 15;
    public string Text0 = "text-0", Text1 = "text-1", Text2 = "text-2", Text3 = "text-3",
        Text4 = "text-4", Text5 = "text-5", Text6 = "text-6", Text7 = "text-7";
    public readonly string LongText = new string('x', 140);
    public PipelineLeaf Leaf0 = new PipelineLeaf(30), Leaf1 = new PipelineLeaf(31),
        Leaf2 = new PipelineLeaf(32), Leaf3 = new PipelineLeaf(33);
    public int[] Numbers = { 20, 21 }, Empty = new int[0], MoreNumbers = { 22, 23 };
    public string[] Texts = new string[40];
    public object[] Objects = new object[40];
    public PipelineStruct Struct = new PipelineStruct("struct", 71);
    public static string StaticText = "static";
    public static int StaticNumber = 42;
    public static PipelineLeaf StaticLeaf = new PipelineLeaf(44);
    public int Locked { get { return 123; } }

    public PipelineData()
    {
        for (int i = 0; i < 40; ++i)
        {
            Texts[i] = i == 39 ? new string('z', 160) : "item-" + i;
            switch (i % 5)
            {
                case 0: Objects[i] = "object-" + i; break;
                case 1: Objects[i] = new PipelineLeaf(i); break;
                case 2: Objects[i] = i; break;
                case 3: Objects[i] = new int[] { i }; break;
                default: Objects[i] = null; break;
            }
        }
        GC.KeepAlive(StaticNumber);
    }
}

sealed class PipelineLeaf
{
    public int Number;
    public PipelineLeaf(int number) { Number = number; }
}

struct PipelineStruct
{
    public string Label;
    public int Number;
    public PipelineStruct(string label, int number) { Label = label; Number = number; }
}
#elif DELAYED_ASSEMBLY
public class DelayedTarget
{
    static void Main(string[] args)
    {
        if (args[0] == "delayed")
            Run();
        else
            Throw();
    }

    public static void Run()
    {
        Console.WriteLine("delayed"); // Delayed assembly breakpoint
    }

    public static void Throw()
    {
        try
        {
            throw new DelayedException();
        }
        catch (DelayedException)
        {
            Console.WriteLine("delayed caught");
        }
    }
}

public class DelayedException : Exception
{
}
#else
class MonoTarget
{
    readonly int hp = 31;

    sealed class Holder
    {
        public int Reads;
        public int Mutable = 5;
        public readonly Child Nested = new Child();
        public Child Auto { get; private set; }

        public Holder()
        {
            Auto = new Child();
        }

        public int Locked
        {
            get
            {
                Reads++;
                return 7;
            }
        }
    }

    sealed class Child
    {
        public int Value = 17;
    }

    static void Main(string[] args)
    {
        if (args.Length != 0 && args[0] == "locator")
        {
            // The adapter discovers the test's dedicated Unity.exe by PID.
            Console.ReadLine();
            return;
        }

        if (args.Length != 0 && args[0] == "type-load")
        {
            Console.WriteLine("ready");
            string name;
            while ((name = Console.ReadLine()) != null)
            {
                if (name == "delayed" || name == "delayed-exception")
                {
                    var domain = AppDomain.CreateDomain("Delayed");
                    domain.ExecuteAssembly(args[1], null, new[] { name });
                    AppDomain.Unload(domain);
                }
                else
                {
                    var type = Assembly.GetExecutingAssembly().GetType(name, true);
                    if (type.IsGenericTypeDefinition)
                        type = type.MakeGenericType(typeof(int));
                    type.GetMethod("Run").Invoke(null, null);
                }
                Console.WriteLine(name + " complete");
            }
            return;
        }

#if PIPELINE_MODE
        Console.WriteLine("ready");
        Console.ReadLine();
        PipelineFrames.Frame01(new PipelineData());
        Console.ReadLine();
#else
        new MonoTarget().RunLoop(13);
#endif
    }

#if PIPELINE_MODE
    internal static void PipelineStop(PipelineData data)
    {
        Console.WriteLine(data.Int0 + "|" + PipelineData.StaticNumber + "|" + data.Texts[2]); // Pipeline breakpoint
    }
#endif

    void RunLoop(int parameter)
    {
        var count = 0;
        var text = "before";
        var holder = new Holder();
        var samples = new int[70];
        samples[1] = 41;
        var items = new[] { new Child(), new Child() };
        var list = new List<int>(samples);
        var @class = 59;
        while (true)
        {
            count = Increment(count); // Breakpoint
            Console.WriteLine(count);
            GC.KeepAlive(text);
            GC.KeepAlive(holder);
            GC.KeepAlive(samples);
            GC.KeepAlive(items);
            GC.KeepAlive(list);
            GC.KeepAlive(@class);
            GC.KeepAlive(parameter);
            GC.KeepAlive(hp);
            Thread.Sleep(50);
        }
    }

    static int Increment(int value)
    {
        return value + 1;
    }
}

class AlreadyLoadedType
{
    public static void Run()
    {
        Console.WriteLine("already loaded"); // Already-loaded breakpoint
    }
}

class PendingType
{
    public static void Run()
    {
        Console.WriteLine("first invocation"); // Pending breakpoint
    }
}

class OuterType
{
    public class Middle
    {
        public class Nested
        {
            public static void Run()
            {
                Console.WriteLine("nested"); // Nested breakpoint
            }
        }
    }
}

class GenericType<T>
{
    public static void Run()
    {
        Console.WriteLine(typeof(T).Name); // Generic breakpoint
    }
}

class GeneratedType
{
    delegate string RenderValue();

    public static void Run()
    {
        string tag = "lambda";
        RenderValue value = () =>
        {
            return Render(tag); // Lambda breakpoint
        };
        Console.WriteLine(value());
        foreach (var item in Iterate())
            Console.WriteLine(item);
    }

    static string Render(string text)
    {
        return text;
    }

    static IEnumerable<int> Iterate()
    {
        yield return 73; // Iterator breakpoint
    }
}
#endif
