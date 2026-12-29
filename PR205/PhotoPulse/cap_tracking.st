FUNCTION_BLOCK cap_tracking
VAR_INPUT
    sensor_trigger : BOOL;        // Один фронт RTRIG на крышку
    current_position : UDINT;     // Энкодер, движение вперёд
    camera_offset : UDINT;
    position_tolerance : UDINT;
    drop_offset : UDINT;
    drop_tolerance : UDINT;
    start_capture : UDINT;        // 16700. 0 стоп, 1 съёмка, 2 пауза перед запуском анализа
    start_processing_analyse : UDINT; // 16400
    drop_status_pc : UDINT;       // 16465. Обычный или совмещённый результат. FBD сбрасывает в 0
    drop_allowed : UDINT;         // 16401
    pulse_ms : UDINT;             // 16466
    drop_busy : BOOL;             // Выход TP предыдущего цикла
    test_mode : UDINT;            // 16714. Ненулевое значение блокирует работу линии
    geometry_hold : UDINT;        // 16716. 1 = ПК записывает расстояния и допуски
    photo_pulse_ms : UDINT := 10; // 16726. Длительность импульса К7, мс
END_VAR
VAR_OUTPUT
    photo_signal : BOOL := FALSE;
    drop_signal : BOOL := FALSE;
    photo_objects_count : UDINT := 0;
    all_objects_count : UDINT := 0;
    photo_missed_count : UDINT := 0;
    drop_missed_count : UDINT := 0;
    no_quality_count : UDINT := 0;
    sync_fault : BOOL := FALSE;
    config_error : BOOL := FALSE;
    queue_count : UDINT := 0;
    queue_peak : UDINT := 0;
    overflow_count : UDINT := 0;
    count_all_signals : UDINT := 0;
    count_good_signals : UDINT := 0;
    count_bad_signals : UDINT := 0;
    ignored_signals : UDINT := 0;
    dropped_objects_count : UDINT := 0;
    drop_disabled_count : UDINT := 0;
    count_clear_buffers : UDINT := 0;
    discarded_count : UDINT := 0;
    waiting_quality : UDINT := 0;
    tracking_status : UDINT := 0; // 16702. 0 норма, 1 сбой, 2 параметры, 3 тест, 4 сброс, 5 запись геометрии, 6 сохранены прежние окна
    valve_enable : BOOL := FALSE; // Дополнительное разрешение K8 после таймера сдува
    start_phase : UDINT := 0;    // 16718. 201 просмотр, 202 пауза, 203 готов, 204 анализ (качество с номером фото)
    fault_reason : UDINT := 0;   // 16720. Первая причина сбоя в текущем сеансе
    capture_photos : UDINT := 0; // 16722. Импульсы за сеанс захвата, включая просмотр
    start_skipped : UDINT := 0;  // 16724. Прошли окно фото за время запуска
END_VAR
VAR
    photo_timer : SYS.TP;
    photo_gap : SYS.TP;
    // 16 записей. Цели фото и сдува, состояние, два допуска, расстояние до сдува, ID фото.
    // 3 = до фото, 0 = ждём ответ, 1 = OK, 2 = NG, 4 = без проверки, 5 = завершена.
    caps : ARRAY[0..111] OF UDINT;
    photo_dist : UDINT := 0;
    drop_dist : UDINT := 0;
    photo_tol : UDINT := 0;
    drop_tol : UDINT := 0;
    photo_pending : BOOL := FALSE;
    first_idx : UDINT := 0;
    idx : UDINT := 0;
    pos : UDINT := 0;
    n : UDINT := 0;
    remaining : UDINT := 0;
    capture : BOOL := FALSE;
    analyse : BOOL := FALSE;
    paused : BOOL := FALSE;
    was_paused : BOOL := FALSE;
    was_capture : BOOL := FALSE;
    was_analyse : BOOL := FALSE;
    photo_busy : BOOL := FALSE;
    photo_request : BOOL := FALSE;
    photo_width : UDINT := 10;
    photo_was_high : BOOL := FALSE;
    drop_high : BOOL := FALSE;
    quality_code : UDINT := 0;
    quality_id : UDINT := 0;
    age : UDINT := 0;
    recent_photos : UDINT := 0;
    retain_geometry : BOOL := FALSE;
    consume : BOOL := FALSE;
    remove_cap : BOOL := FALSE;
    past_target : BOOL := FALSE;
    test_lock : BOOL := FALSE;
    missed_before : UDINT := 0;
    mark_gap : BOOL := FALSE;
END_VAR

// К7 формируется в конце цикла. Пока таймер импульса или паузы занят,
// следующая крышка остаётся в очереди до конца своего окна съёмки.
photo_request := FALSE;
drop_high := drop_signal;
drop_signal := FALSE;
// Тест исключает как новые команды, так и продолжение импульса TP на K8.
// Нельзя возобновлять работу по оставшимся от предыдущего запуска командам.
IF test_mode <> 0 THEN
    test_lock := TRUE;
    sync_fault := FALSE;
ELSIF (start_capture = 0) AND (start_processing_analyse = 0) AND
      (drop_status_pc = 0) AND NOT drop_busy THEN
    test_lock := FALSE;
END_IF;
capture := ((start_capture = 1) OR (start_capture = 2)) AND NOT test_lock;
paused := capture AND (start_capture = 2);
analyse := capture AND NOT paused AND (start_processing_analyse = 1);
// Пока ПК пишет несколько регистров, используем предыдущую полную геометрию.
// Некорректная запись на ходу не меняет действующие окна или очередь.
// При первом запуске без проверенной геометрии остаётся защита с кодом 5.
retain_geometry := analyse AND was_analyse AND NOT config_error AND
    (((camera_offset > 0) AND (position_tolerance > camera_offset)) OR
    ((drop_offset > 0) AND ((drop_offset <= camera_offset) OR
    (drop_tolerance >= (drop_offset - camera_offset)))));
IF (geometry_hold = 0) AND NOT retain_geometry THEN
    photo_dist := camera_offset;
    photo_tol := position_tolerance;
    drop_dist := drop_offset;
    drop_tol := drop_tolerance;
    IF photo_dist = 0 THEN
        photo_tol := 0;
    END_IF;
END_IF;
config_error := NOT test_lock AND ((photo_tol > photo_dist) OR
    ((analyse OR paused) AND (drop_dist > 0) AND ((drop_dist <= photo_dist) OR
    (drop_tol >= (drop_dist - photo_dist)))));
// Нулевое время или отсутствие позиции сдува отключает только клапан.
valve_enable := (drop_allowed = 1) AND (pulse_ms > 0) AND (drop_dist > 0) AND analyse;

// В просмотре в очереди остаются только крышки ДО фото. Сохраняем их
// и новые фронты в паузе. Результаты предыдущего анализа не переносим.
IF (capture <> was_capture) OR (was_analyse AND NOT analyse) THEN
    discarded_count := discarded_count + queue_count;
    count_clear_buffers := count_clear_buffers + 1;
    first_idx := 0;
    queue_count := 0;
END_IF;
IF NOT capture THEN
    capture_photos := 0;
END_IF;
IF (paused AND NOT was_paused) OR (capture AND NOT was_capture) THEN
    recent_photos := 0;
    start_skipped := 0;
    fault_reason := 0;
    sync_fault := FALSE;
END_IF;

// Фазы подтверждаются только после цикла ПР. Статус 203 удерживается
// до команды 16700=1. Прямой запуск из просмотра запрещён.
IF NOT capture THEN
    start_phase := 0;
ELSIF paused THEN
    IF photo_busy OR drop_busy OR (drop_status_pc <> 0) OR config_error OR sync_fault THEN
        start_phase := 0;
    ELSIF start_processing_analyse = 0 THEN
        start_phase := 202;
    ELSIF (start_processing_analyse = 1) AND ((start_phase = 202) OR (start_phase = 203)) THEN
        start_phase := 203;
    ELSE
        start_phase := 0;
    END_IF;
ELSIF NOT analyse THEN
    start_phase := 201;
ELSIF (start_phase = 203) OR (start_phase = 204) THEN
    start_phase := 204;
ELSE
    start_phase := 0;
    IF NOT sync_fault THEN
        fault_reason := 6;
    END_IF;
    sync_fault := TRUE;
END_IF;
was_capture := capture;
was_analyse := analyse;
waiting_quality := 0;

IF capture AND config_error THEN
    IF NOT sync_fault THEN
        fault_reason := 5;
    END_IF;
    sync_fault := TRUE;
    discarded_count := discarded_count + queue_count;
    queue_count := 0;
    first_idx := 0;
END_IF;

// Никогда не вытеснять живую запись. Лишняя крышка не получит импульс.
IF capture AND sensor_trigger THEN
    all_objects_count := all_objects_count + 1;
    IF config_error THEN
        photo_missed_count := photo_missed_count + 1;
    ELSIF queue_count >= 16 THEN
        overflow_count := overflow_count + 1;
        photo_missed_count := photo_missed_count + 1;
        IF NOT sync_fault THEN
            fault_reason := 3;
        END_IF;
        sync_fault := TRUE;
    ELSE
        idx := (first_idx + queue_count) MOD 16;
        pos := idx * 7;
        caps[pos] := current_position + photo_dist;
        caps[pos + 1] := current_position + drop_dist;
        caps[pos + 2] := 3;
        caps[pos + 3] := photo_tol;
        caps[pos + 4] := drop_tol;
        caps[pos + 5] := drop_dist;
        queue_count := queue_count + 1;
        IF queue_count > queue_peak THEN
            queue_peak := queue_count;
        END_IF;
    END_IF;
END_IF;

// Один FC06. Код 1 = OK, 2 = NG, 3 = без проверки.
// Старший бит 1: прежний формат, ID фото по модулю 8192.
// Старший бит 0: 1..15 пропусков в битах 14..11, ID по модулю 512 в битах 10..2.
// Проверяем до выдачи нового импульса К7 в этом цикле.
consume := analyse AND (drop_status_pc <> 0);
IF consume THEN
    count_all_signals := count_all_signals + 1;
    quality_code := drop_status_pc MOD 4;
    missed_before := 0;
    IF drop_status_pc >= 32768 THEN
        quality_id := (drop_status_pc MOD 32768) / 4;
        age := ((capture_photos MOD 8192) + 8192 - quality_id) MOD 8192;
    ELSE
        missed_before := drop_status_pc / 2048;
        age := ((capture_photos MOD 512) + 512 - ((drop_status_pc MOD 2048) / 4)) MOD 512;
        quality_id := ((capture_photos MOD 8192) + 8192 - age) MOD 8192;
    END_IF;
    IF (drop_status_pc < 2048) OR (drop_status_pc > 65535) OR (quality_code = 0) THEN
        IF NOT sync_fault THEN
            fault_reason := 4;
        END_IF;
        sync_fault := TRUE;
    ELSIF ((age + missed_before) >= recent_photos) OR
          ((missed_before > 0) AND ((age + missed_before) >= 16)) THEN
        IF NOT sync_fault THEN
            fault_reason := 1;
        END_IF;
        sync_fault := TRUE;
    END_IF;

    // Только для совмещённого слова. Идём от новых крышек к старым.
    // Сначала ищем ожидающую результат крышку, ещё не проехавшую сдув.
    // Только после неё отмечаем точные ID пропусков. Повторный ответ,
    // ушедшая крышка и пропуск сообщения Modbus не меняют соседние записи.
    IF (missed_before > 0) AND NOT sync_fault THEN
        mark_gap := FALSE;
        idx := (first_idx + queue_count) MOD 16;
        n := queue_count;
        WHILE n > 0 DO
            idx := (idx + 15) MOD 16;
            pos := idx * 7;
            IF caps[pos + 2] = 0 THEN
                IF caps[pos + 6] = quality_id THEN
                    remaining := caps[pos + 1] - current_position;
                    mark_gap := (caps[pos + 5] = 0) OR (remaining <= 2147483647);
                ELSIF mark_gap THEN
                    remaining := (quality_id + 8192 - caps[pos + 6]) MOD 8192;
                    IF (remaining > 0) AND (remaining <= missed_before) THEN
                        caps[pos + 2] := 4;
                    END_IF;
                END_IF;
            END_IF;
            n := n - 1;
        END_WHILE;
    END_IF;
END_IF;

idx := first_idx;
n := queue_count;
photo_pending := FALSE;
WHILE n > 0 DO
    pos := idx * 7;
    remove_cap := FALSE;
    // Разность UDINT по модулю 2^32. Дистанции и шаг цикла меньше 2^31.
    IF caps[pos + 2] = 0 THEN
        remaining := caps[pos + 1] - current_position;
        IF ((caps[pos + 5] = 0) OR (remaining <= 2147483647)) AND consume AND NOT sync_fault
            AND (caps[pos + 6] = quality_id) THEN
            caps[pos + 2] := quality_code;
            consume := FALSE;
            IF quality_code = 1 THEN
                count_good_signals := count_good_signals + 1;
            ELSIF quality_code = 2 THEN
                count_bad_signals := count_bad_signals + 1;
            ELSE
                caps[pos + 2] := 4;
            END_IF;
        END_IF;
    END_IF;

    IF caps[pos + 2] = 3 THEN
        remaining := caps[pos] - current_position;
        IF remaining > 2147483647 THEN
            IF paused OR was_paused THEN
                start_skipped := start_skipped + 1;
            END_IF;
            caps[pos + 2] := 4;
            photo_missed_count := photo_missed_count + 1;
        ELSIF NOT paused AND NOT (analyse AND sync_fault) AND (remaining <= caps[pos + 3]) AND NOT photo_busy AND NOT photo_request AND NOT photo_pending THEN
            // Одна команда и один ID фото. Значение фиксируется до конца импульса.
            photo_request := TRUE;
            photo_width := photo_pulse_ms;
            IF (photo_width = 0) OR (photo_width > 65535) THEN
                photo_width := 10;
            ELSIF photo_width < 5 THEN
                photo_width := 5;
            END_IF;
            capture_photos := capture_photos + 1;
            caps[pos + 6] := capture_photos MOD 8192;
            IF analyse AND (recent_photos < 4096) THEN
                recent_photos := recent_photos + 1;
            END_IF;
            photo_objects_count := photo_objects_count + 1;
            caps[pos + 2] := 0;
        ELSE
            // После сокращения расстояния новая крышка не обгоняет предыдущую.
            photo_pending := TRUE;
        END_IF;
    END_IF;

    IF NOT analyse THEN
        remove_cap := caps[pos + 2] <> 3;
    ELSIF caps[pos + 5] = 0 THEN
        // Без отбраковщика забываем старый пропуск при следующем ответе.
        IF caps[pos + 2] = 0 THEN
            IF consume AND NOT sync_fault AND (((capture_photos MOD 8192) + 8192 - caps[pos + 6]) MOD 8192 > age) THEN
                remove_cap := TRUE;
            ELSE
                waiting_quality := waiting_quality + 1;
            END_IF;
        ELSIF caps[pos + 2] <> 3 THEN
            IF caps[pos + 2] = 2 THEN
                drop_disabled_count := drop_disabled_count + 1;
            END_IF;
            remove_cap := TRUE;
        END_IF;
    ELSE
        remaining := caps[pos + 1] - current_position;
        past_target := remaining > 2147483647;
        IF caps[pos + 2] = 0 THEN
            // Ждём до самой точки сдува, даже если уже вошли в окно допуска.
            IF past_target OR (remaining = 0) THEN
                no_quality_count := no_quality_count + 1;
                // 16708: истёк срок именно этого фото. Без сдува и без блокировки.
                remove_cap := TRUE;
            ELSE
                waiting_quality := waiting_quality + 1;
            END_IF;
        ELSIF (remaining <= caps[pos + 4]) OR past_target THEN
            IF caps[pos + 2] = 2 THEN
                IF NOT valve_enable THEN
                    drop_disabled_count := drop_disabled_count + 1;
                    remove_cap := TRUE;
                ELSIF NOT past_target AND NOT drop_busy AND NOT drop_high AND NOT drop_signal THEN
                    drop_signal := TRUE;
                    dropped_objects_count := dropped_objects_count + 1;
                    remove_cap := TRUE;
                ELSIF past_target OR (remaining = 0) THEN
                    drop_missed_count := drop_missed_count + 1;
                    remove_cap := TRUE;
                END_IF;
            ELSIF (caps[pos + 2] = 1) OR (caps[pos + 2] = 4) THEN
                remove_cap := TRUE;
            END_IF;
        END_IF;
    END_IF;
    // Если более ранняя крышка ещё ждёт, помечаем завершённую запись.
    IF remove_cap THEN
        caps[pos + 2] := 5;
    END_IF;
    IF (idx = first_idx) AND (caps[pos + 2] = 5) THEN
        first_idx := (first_idx + 1) MOD 16;
        queue_count := queue_count - 1;
    END_IF;
    idx := (idx + 1) MOD 16;
    n := n - 1;
END_WHILE;
IF consume THEN
    ignored_signals := ignored_signals + 1;
END_IF;
// Оба таймера вызываются в каждом цикле, в том числе при остановке.
// После спада выдерживаем минимум 5 мс до разрешения новой команды.
photo_timer(I := photo_request, T := UDINT_TO_TIME(photo_width));
photo_gap(I := (photo_was_high AND NOT photo_timer.Q), T := T#5ms);
photo_was_high := photo_timer.Q;
photo_busy := photo_timer.Q OR photo_gap.Q;
// Пауза синхронизации даёт импульсу закончиться. Стоп захвата и тест
// гасят К7 сразу. Старый импульс не может появиться при повторном пуске.
photo_signal := capture AND (photo_request OR photo_signal) AND photo_timer.Q;
was_paused := paused;
IF (analyse OR paused) AND sync_fault THEN
    start_phase := 0;
END_IF;
IF test_mode <> 0 THEN
    tracking_status := 3;
ELSIF test_lock THEN
    tracking_status := 4;
ELSIF capture AND config_error THEN
    tracking_status := 2;
ELSIF (analyse OR paused) AND sync_fault THEN
    tracking_status := 1;
ELSIF geometry_hold <> 0 THEN
    tracking_status := 5;
ELSIF retain_geometry THEN
    tracking_status := 6;
ELSE
    tracking_status := 0;
END_IF;
END_FUNCTION_BLOCK
