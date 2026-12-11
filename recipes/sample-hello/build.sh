#!/usr/bin/env bash
source "$RECOMP_LIB"
TOTAL=4

step 1 $TOTAL "Checking your input file"
MSG="$(input_path message)"
info "Using $MSG ($(stat -c %s "$MSG") bytes)"
if [[ ! -s "$MSG" ]]; then
    fail "The text file is empty. Put some text in it and try again."
fi

step 2 $TOTAL "Generating source code"
mkdir -p "$WORK/gen" "$WORK/build"
cp "$MSG" "$WORK/gen/message.txt"
(cd "$WORK/gen" && xxd -i message.txt > message.h)

step 3 $TOTAL "Compiling a Windows program"
CFLAGS=(-O2 -s)
if [[ "$BUILD_TYPE" == "debug" ]]; then CFLAGS=(-O0 -g); fi
if [[ "$STYLE" == "fancy" ]]; then CFLAGS+=(-DFANCY); fi
x86_64-w64-mingw32-gcc "${CFLAGS[@]}" -static -I"$WORK/gen" \
    -o "$WORK/build/${PROGRAM_NAME}.exe" "$RECIPE/src/main.c"

step 4 $TOTAL "Copying the result to your output folder"
publish "$WORK/build/${PROGRAM_NAME}.exe"
done_ok
