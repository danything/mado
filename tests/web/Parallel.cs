// 試験は並べて走らせる。ファイルごとに別のページで動き、同時に開くページは WebSuite.Slots で絞る
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]
