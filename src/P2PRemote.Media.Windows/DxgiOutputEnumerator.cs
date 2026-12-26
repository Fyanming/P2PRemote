using Vortice.DXGI;

namespace P2PRemote.Media.Windows;

public sealed record DxgiOutputInfo(
    int AdapterIndex,
    int OutputIndex,
    string AdapterName,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool AttachedToDesktop)
{
    public bool IsPrimaryCandidate => AttachedToDesktop && Left == 0 && Top == 0;

    public override string ToString() =>
        $"Adapter[{AdapterIndex}] {AdapterName} / Output[{OutputIndex}] {DeviceName} {Width}x{Height} @ ({Left},{Top}) attached={AttachedToDesktop}";
}

/// <summary>
/// 枚举所有 DXGI 适配器及其输出。虚拟显示器/多显卡环境下主显示可能不在默认适配器上，
/// Desktop Duplication 必须使用拥有目标输出的适配器创建设备。
/// </summary>
public sealed record DxgiAdapterInfo(int AdapterIndex, string Name);

public static class DxgiOutputEnumerator
{
    public static List<DxgiAdapterInfo> EnumerateAdapters()
    {
        var list = new List<DxgiAdapterInfo>();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint adapterIndex = 0; adapterIndex < 16; adapterIndex++)
        {
            IDXGIAdapter? adapter = null;
            try
            {
                var result = factory.EnumAdapters(adapterIndex, out adapter);
                if (result.Failure || adapter is null)
                {
                    break;
                }
                string name;
                try
                {
                    name = adapter.Description.Description;
                }
                catch
                {
                    name = $"Adapter{adapterIndex}";
                }
                list.Add(new DxgiAdapterInfo((int)adapterIndex, name));
            }
            catch
            {
                break;
            }
            finally
            {
                adapter?.Dispose();
            }
        }
        return list;
    }

    public static List<DxgiOutputInfo> EnumerateAll()
    {
        var list = new List<DxgiOutputInfo>();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint adapterIndex = 0; adapterIndex < 16; adapterIndex++)
        {
            IDXGIAdapter? adapter = null;
            try
            {
                var result = factory.EnumAdapters(adapterIndex, out adapter);
                if (result.Failure || adapter is null)
                {
                    break;
                }
                string adapterName;
                try
                {
                    adapterName = adapter.Description.Description;
                }
                catch
                {
                    adapterName = $"Adapter{adapterIndex}";
                }

                for (uint outputIndex = 0; outputIndex < 16; outputIndex++)
                {
                    IDXGIOutput? output = null;
                    try
                    {
                        var outputResult = adapter.EnumOutputs(outputIndex, out output);
                        if (outputResult.Failure || output is null)
                        {
                            break;
                        }
                        var desc = output.Description;
                        var rect = desc.DesktopCoordinates;
                        list.Add(new DxgiOutputInfo(
                            (int)adapterIndex,
                            (int)outputIndex,
                            adapterName,
                            desc.DeviceName ?? $"Output{outputIndex}",
                            rect.Left,
                            rect.Top,
                            rect.Right - rect.Left,
                            rect.Bottom - rect.Top,
                            desc.AttachedToDesktop));
                    }
                    catch
                    {
                        break;
                    }
                    finally
                    {
                        output?.Dispose();
                    }
                }
            }
            catch
            {
                break;
            }
            finally
            {
                adapter?.Dispose();
            }
        }
        return list;
    }
}
