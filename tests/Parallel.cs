// 試験は並べて走らせる。並べられないクラスは [DoNotParallelize] を付ける
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
