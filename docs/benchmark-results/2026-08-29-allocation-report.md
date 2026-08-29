```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26100.9106/24H2/2024Update/HudsonValley)
Intel Core Ultra 7 255H 2.00GHz, 1 CPU, 16 logical and 16 physical cores
.NET SDK 10.0.303
  [Host]     : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v3
  DefaultJob : .NET 10.0.11 (10.0.11, 10.0.1126.37416), X64 RyuJIT x86-64-v3


```
| Method                                                      | SkuSetSize | Mean       | Error     | StdDev     | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------------------------------------------ |----------- |-----------:|----------:|-----------:|------:|--------:|-------:|----------:|------------:|
| **&#39;Naive: string key, reflection JSON&#39;**                        | **1**          | **401.884 ns** | **6.0174 ns** |  **5.6287 ns** |  **1.00** |    **0.02** | **0.0157** |     **600 B** |        **1.00** |
| &#39;Optimized: span key, source-generated JSON, pooled writer&#39; | 1          | 152.164 ns | 3.0131 ns |  4.2240 ns |  0.38 |    0.01 |      - |         - |        0.00 |
| &#39;Serialize only: reflection&#39;                                | 1          | 398.954 ns | 6.3270 ns |  6.7698 ns |  0.99 |    0.02 | 0.0157 |     600 B |        1.00 |
| &#39;Serialize only: source-generated&#39;                          | 1          | 139.658 ns | 2.7851 ns |  4.0824 ns |  0.35 |    0.01 |      - |         - |        0.00 |
| &#39;Lookup only: Dictionary + string key&#39;                      | 1          |   7.254 ns | 0.1757 ns |  0.3078 ns |  0.02 |    0.00 |      - |         - |        0.00 |
| &#39;Lookup only: FrozenDictionary + span key&#39;                  | 1          |   4.828 ns | 0.0905 ns |  0.0847 ns |  0.01 |    0.00 |      - |         - |        0.00 |
|                                                             |            |            |           |            |       |         |        |           |             |
| **&#39;Naive: string key, reflection JSON&#39;**                        | **1000**       | **431.731 ns** | **5.4129 ns** |  **4.7984 ns** |  **1.00** |    **0.02** | **0.0157** |     **600 B** |        **1.00** |
| &#39;Optimized: span key, source-generated JSON, pooled writer&#39; | 1000       | 169.422 ns | 3.2539 ns |  3.8736 ns |  0.39 |    0.01 |      - |         - |        0.00 |
| &#39;Serialize only: reflection&#39;                                | 1000       | 398.540 ns | 7.8019 ns | 13.8678 ns |  0.92 |    0.03 | 0.0157 |     600 B |        1.00 |
| &#39;Serialize only: source-generated&#39;                          | 1000       | 139.919 ns | 2.7864 ns |  3.0971 ns |  0.32 |    0.01 |      - |         - |        0.00 |
| &#39;Lookup only: Dictionary + string key&#39;                      | 1000       |   7.803 ns | 0.1877 ns |  0.2923 ns |  0.02 |    0.00 |      - |         - |        0.00 |
| &#39;Lookup only: FrozenDictionary + span key&#39;                  | 1000       |   9.396 ns | 0.2051 ns |  0.2362 ns |  0.02 |    0.00 |      - |         - |        0.00 |
