# Referência de transcrição local em CPU

**Rodada de 3 de dezembro de 2026.** Português brasileiro, Intel Core i7-11800H, seis threads e execução local pelo motor do Verso. Os tempos são observações de uma execução por configuração e excluem o download do modelo. A rodada foi executada no checkout local antes da integra??o com as mudan?as da main remota.

## Configurações

- TAGARELA anterior e TAGARELA v2, ambos Parakeet TDT 0.6B v3 com pesos ONNX INT8. Cada recorte foi executado com o Silero acústico ligado e desligado. No modo ligado, o reconhecedor usa `VERSO_PARAKEET_SILERO_VAD=acoustic`.
- Whisper Large-v3 completo (`ggml-large-v3.bin`, qualidade `High` no Verso), com a segmentação do motor Whisper. Foi executado nos recortes de 45 s, 2 min e 5 min.

## Recortes e referências

Os arquivos estão em `benchmarks-locais/transcricao-2026-12-03/`, ignorados pelo Git. A gravação, as referências e os WAVs ficam em `corpus/`. As saídas por configuração, em JSON e TXT com timestamps, ficam em `resultados/`.

- **45 s (06:10–06:55, 108 palavras).** `corpus/comparacao-dialogos/0610-0655/recorte.wav`, com a referência ao lado.
- **2 min (00:00–02:00, 295 palavras).** `corpus/comparacao-dialogos/0000-0200/recorte.wav`. Para calcular o WER, a referência termina em “funções vitais”, pois o parágrafo anotado a partir de 00:42 continua além do corte.
- **5 min (00:00–05:00, 789 palavras).** `corpus/recorte-5-min.wav`, extraído do início do M4A em PCM mono de 16 kHz. A referência vem da transcrição da gravação e foi alinhada pelo texto até “anencefalia e…”.
- **39,1 s (recorte adicional, 84 palavras).** `corpus/comparacao-dialogos/recorte.wav`, com a referência ao lado. Foi usada apenas a parte da referência com início anterior ao final do áudio. Testado apenas com os modelos TAGARELA.

## Resultados

WER é a taxa de erro por palavra. Some substituições, inserções e omissões e divida pelo número de palavras da referência. A comparação ignora diferenças de maiúsculas, acentos e pontuação.

| Recorte | Modelo | Silero acústico | WER | Tempo em CPU (s) | Segmentos |
| --- | --- | --- | ---: | ---: | ---: |
| 45 s | TAGARELA anterior | Desligado | 15,74% | 2,2 | 2 |
| 45 s | TAGARELA anterior | Ligado | 15,74% | 3,8 | 9 |
| 45 s | TAGARELA v2 | Desligado | 17,59% | 1,9 | 2 |
| 45 s | TAGARELA v2 | Ligado | 15,74% | 4,1 | 7 |
| 45 s | Whisper Large-v3 | — | 16,67% | 122,3 | 19 |
| 2 min | TAGARELA anterior | Desligado | 18,31% | 5,9 | 7 |
| 2 min | TAGARELA anterior | Ligado | 17,63% | 12,0 | 11 |
| 2 min | TAGARELA v2 | Desligado | 21,69% | 5,0 | 7 |
| 2 min | TAGARELA v2 | Ligado | 21,36% | 9,1 | 11 |
| 2 min | Whisper Large-v3 | — | 13,90% | 184,0 | 42 |
| 5 min | TAGARELA anterior | Desligado | 20,41% | 9,9 | 14 |
| 5 min | TAGARELA anterior | Ligado | 19,90% | 20,5 | 21 |
| 5 min | TAGARELA v2 | Desligado | 17,87% | 12,7 | 14 |
| 5 min | TAGARELA v2 | Ligado | 16,98% | 23,0 | 23 |
| 5 min | Whisper Large-v3 | — | 15,97% | 424,4 | 122 |
| 39,1 s | TAGARELA anterior | Desligado | 27,38% | 2,1 | 4 |
| 39,1 s | TAGARELA anterior | Ligado | 27,38% | 4,1 | 7 |
| 39,1 s | TAGARELA v2 | Desligado | 33,33% | 1,7 | 4 |
| 39,1 s | TAGARELA v2 | Ligado | 33,33% | 3,2 | 7 |

## Observações para as próximas comparações

- **45 s:** no TAGARELA v2, o Silero acústico reduziu o WER de 17,59% para 15,74% e aumentou os segmentos de 2 para 7. Ainda houve perguntas e respostas no mesmo segmento. O Whisper separou mais falas e grafou “CRAS” e “UTI” corretamente.
- **2 min:** o Whisper teve o menor WER (13,90%), mas trocou “incompatível com a vida” por “compatível com a vida” em uma fala.
- **5 min:** o Whisper reduziu o WER de 16,98% para 15,97% frente ao v2 com Silero acústico, com 424,4 s de processamento contra 23,0 s. Os dois TAGARELA omitiram a intervenção curta “É muito desumano”. O Whisper registrou “É desumano”.
- A contagem de segmentos ajuda a observar mudanças nos cortes. Atribuição e fronteiras de locutor não foram pontuadas.
- Os recortes pertencem a uma só gravação e se sobrepõem. Compare novas rodadas por recorte usando os mesmos WAVs, referências e normalização. Registre versão do modelo, modo de segmentação, threads e tempo. Os resultados valem para estas amostras.
