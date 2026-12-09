# PokeIdle Multi

App leve para Windows que roda 4 contas do [PokeIdle](https://pokeidle.io/app) ao mesmo tempo, num único processo do navegador (WebView2), cada conta com o próprio perfil isolado.

## Recursos

- 4 contas em grade 2x2 ou com uma em foco (Ctrl+1..4, Ctrl+0 volta à grade)
- Cada conta renderiza como 1920x1080 a 100%, em qualquer tamanho de tela
- Voltar/avançar, e cada conta reabre na mesma página e rolagem
- Volume individual, mudo por conta e "Mutar/Desmutar todas" (Ctrl+M)
- Resolução interna reduzida (75/50/35%) para economizar GPU, mantendo o layout em 1920x1080
- Contador e limite de FPS, menos animações, desligar a visualização de uma conta mantendo-a rodando
- Bandeja do sistema: continua rodando em segundo plano, com opção de congelar as contas e de iniciar com o Windows
- Economia de CPU/RAM: pausa o desenho das contas ocultas, descarrega contas paradas no login, manda memória ociosa para o disco
- Extensão [/hunt for PokeIdle](https://pokeidleguide.io/#hunt) já instalada, com atualização automática pela Chrome Web Store

## Usar

Baixe o `.zip` da última release, extraia numa pasta e abra `PokeIdleMulti.exe`.
Requer Windows 10/11 com o WebView2 Runtime (já vem no Windows 11).

Os dados (logins, configurações) ficam em `%LOCALAPPDATA%\PokeIdleMulti`.

## Compilar

```powershell
.\build.ps1
```

Usa o `csc.exe` do .NET Framework que já vem no Windows; na primeira vez baixa o SDK do WebView2 do NuGet. O resultado fica em `bin\`.

## Créditos

A extensão em `extensions/hunt` é a "/hunt for PokeIdle" (pokeidleguide.io), incluída sem modificações.
