# Fast Free Video Converter

Compactador de vídeos para Windows, em WPF (.NET 8), com interface em português e conversão paralela aproveitando todos os núcleos do processador. Todo o processamento é local — nada é enviado para a internet.

## Recursos

- **Conversão em paralelo** — vários vídeos ao mesmo tempo, dividindo os núcleos entre eles (com um único vídeo, usa todos os núcleos).
- **Aceleração por GPU** quando disponível (NVIDIA NVENC, Intel Quick Sync, AMD AMF), com detecção automática e queda para CPU.
- **HDR → SDR** com tonemap (zscale/tonemap).
- **Comparação antes/depois** de tamanho e opção de manter o original quando o resultado ficaria maior.
- **Arrastar e soltar** arquivos e pastas, miniaturas na fila, progresso com velocidade e ETA.
- **Perfis de velocidade** (rápida/equilibrada/máxima qualidade) e **alvo por tamanho em MB**.
- Áudio AAC é copiado sem reencodar; apenas a primeira faixa é mantida.
- Nunca sobrescreve arquivos: usa o sufixo `_compactado` e numera duplicados.
- Preferências (pasta, qualidade, velocidade, GPU) salvas em `%APPDATA%\FastFreeVideoConverter\settings.json`.

## Requisitos

- Windows 10/11 x64
- [.NET 8 SDK](https://dotnet.microsoft.com/download) para compilar
- **FFmpeg** em `tools\ffmpeg\bin\ffmpeg.exe` — não incluído no repositório porque o binário tem ~158 MB, acima do limite de 100 MB por arquivo do GitHub.
  Sugestão: builds do [BtbN](https://github.com/BtbN/FFmpeg-Builds/releases) (`ffmpeg-master-latest-win64-gpl.zip`); copie `ffmpeg.exe` para `tools\ffmpeg\bin\`.

## Compilar e executar

```bash
dotnet build VideoCompressor/VideoCompressor.csproj -c Release
dotnet run --project VideoCompressor/VideoCompressor.csproj
```

## Gerar o executável único

```bash
dotnet publish VideoCompressor/VideoCompressor.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=None -p:EnableCompressionInSingleFile=true -o .pub
```

Copie `.pub\VideoCompressor.exe` para a raiz, mantendo a pasta `tools` ao lado do executável.

## Comando de conversão usado

```
ffmpeg -y -nostdin -i <origem> -map 0:v:0 -map 0:a:0? -map_metadata -1 -map_chapters -1 \
  -vf <filtros> -c:v libx264 -preset medium -crf 26 -pix_fmt yuv420p \
  -colorspace bt709 -color_trc bt709 -color_primaries bt709 \
  -c:a aac -b:a 160k -movflags +faststart -threads <n> <destino>
```

## Licença

O FFmpeg utilizado é um build **GPLv3**: distribuir o executável junto com o FFmpeg exige respeitar os termos dessa licença.
