# Next steps

Exact next task: implement `src/WireSnd.Core/HomeCinema/ChannelLayout.cs` (speakers, masks, layouts, downmix).

How to build and test on Linux:
```
sudo apt-get install -y dotnet-sdk-10.0
dotnet build WireSnd.slnx -c Release
dotnet test tests/WireSnd.Tests -c Release --filter "FullyQualifiedName~HomeCinema"
```
